using System;

using System.Collections.Generic;

using System.Configuration;

using System.Data;

using System.Data.Entity;

using System.Data.SqlClient;

using System.Linq;

using WebApplication2.DTOs;

using WebApplication2.Infrastructure;

using WebApplication2.Models;

using WebApplication2.Services.Interfaces;


namespace WebApplication2.Services.Implementations
{

    /// <summary>
    /// CRUD for durable weekly recurring-availability rules (dbo.SitterRecurringRule).
    /// The table is NOT part of the frozen Model1.edmx (same additive convention as
    /// dbo.JobSeries), so all data access is parameterized raw SQL on the caller's
    /// EF6 context (JobSeriesRepository pattern); no user input is ever concatenated.
    /// </summary>

    /// <summary>
    /// WEEKDAY CONVENTION (verified, not assumed): 0 = Sunday .. 6 = Saturday �
    /// matching System.DayOfWeek, SetAvailability.jsx getNext4WeekDates dayMap and
    /// RecurringAvailabilityService.DayOfWeekMap.
    /// </summary>

    /// <summary>
    /// DUPLICATE POLICY (D6a + Phase 2C-1): EXACT duplicates (sitter + weekday + 
    /// start + end + effective start + effective end) are rejected among
    /// NON-DELETED rules. Inactive-but-not-deleted rules count as conflicts but
    /// return a distinct suggest-reactivation message and are NEVER changed
    /// implicitly. Overlaps, identical intervals with different effective ranges,
    /// and recreation after soft deletion are always allowed.
    /// </summary>

    /// <summary>
    /// DUPLICATE ENFORCEMENT IS TWO-LAYERED (Phase 2C-1):
    ///   1. A proactive pre-check (EnsureNoExactDuplicate) gives a precise,
    ///      friendly message and names the conflicting rule.
    ///   2. The filtered unique index UX_SitterRecurringRule_ExactDup
    ///      (WHERE IsDeleted = 0) is the authority. SQL Server errors 2601/2627
    ///      raised by it are translated into RecurringRuleConflictException and
    ///      surfaced as HTTP 409 by the controller. This layer closes the residual
    ///      check-then-insert race that the pre-check alone cannot close.
    /// </summary>

    /// <summary>
    /// FEATURE FLAG: EnableRecurringRules � only "true" (case-insensitive) enables;
    /// missing/invalid means DISABLED; enforced FIRST in every public method.
    /// </summary>

    /// <summary>
    /// LIFETIME: soft delete only; CreatedAt preserved on update; UpdatedAt set to
    /// SYSUTCDATETIME() (UTC) on update and delete.
    /// </summary>

    public class RecurringRuleService : IRecurringRuleService, IDisposable
    {

        public static readonly DateTime IndefiniteEffectiveEnd = new DateTime(9999, 12, 31);

        public const string FeatureDisabledMessage = "Recurring availability rules are currently disabled.";

        public const string DuplicateScheduleMessage =
            "An identical recurring schedule already exists for this weekday and time range.";

        private const string RuleColumns =
            "CAST(Rule_ID AS int) AS RuleId, Sitter_ID AS SitterId, CAST(Weekday AS int) AS Weekday, StartTime, EndTime, " +
            "EffectiveStart, EffectiveEnd, City, Latitude, Longitude, RadiusKm, HourlyRate, " +
            "IsActive, CreatedAt, UpdatedAt";

        private const string SqlTimeMax = "00:23:59.9999999";

        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        private readonly bool _featureEnabled;


        public RecurringRuleService()
            : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true, featureEnabledOverride: null)
        {
        }

        public RecurringRuleService(BabySitterBooking_and_BabyMinderEntities db, bool ownsContext = false, bool? featureEnabledOverride = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
            _featureEnabled = featureEnabledOverride ?? ReadFeatureFlag();
        }

        private static bool ReadFeatureFlag()
        {
            return string.Equals(ConfigurationManager.AppSettings["EnableRecurringRules"],
                                  "true", StringComparison.OrdinalIgnoreCase);
        }

        private void EnsureFeatureEnabled()
        {
            if (!_featureEnabled)
                throw new InvalidOperationException(FeatureDisabledMessage);
        }

        // -- Create ------------------------------------------------------------------

        public RecurringRuleDto Create(RecurringRuleRequestDto dto, int authenticatedSitterId)
        {
            EnsureFeatureEnabled();
            var v = Validate(dto, authenticatedSitterId);
            EnsureSitterExists(authenticatedSitterId);
            EnsureNoExactDuplicate(authenticatedSitterId, v, excludeRuleId: 0);
            EnsureNoOverlap(authenticatedSitterId, v, excludeRuleId: 0);

            const string sql =
                "INSERT INTO SitterRecurringRule " +
                "(Sitter_ID, Weekday, StartTime, EndTime, EffectiveStart, EffectiveEnd, " +
                " City, Latitude, Longitude, RadiusKm, HourlyRate, IsActive, IsDeleted, CreatedAt, UpdatedAt) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, 0, SYSUTCDATETIME(), NULL); " +
                "SELECT CAST(SCOPE_IDENTITY() AS int);";

            int newId;
            try
            {
                newId = _db.Database.SqlQuery<int>(sql, CreateInsertParams(v, authenticatedSitterId)).Single();
            }
            catch (Exception ex) when (IsDuplicateKeyError(ex))
            {
                throw new RecurringRuleConflictException(DuplicateScheduleMessage);
            }

            return FindLive(newId, authenticatedSitterId);
        }

        // -- Create Schedule (atomic multi-weekday) -----------------------------------

        /// <summary>
        /// Creates a logical weekly schedule with multiple weekday rules in one atomic
        /// transaction. All rules share the same EffectiveStart/EffectiveEnd, City,
        /// Latitude, Longitude, RadiusKm, and HourlyRate. Weekday time ranges may differ.
        /// </summary>
        public List<RecurringRuleDto> CreateSchedule(
            List<RecurringRuleRequestDto> dtos,
            int authenticatedSitterId)
        {
            EnsureFeatureEnabled();

            if (dtos == null || dtos.Count == 0)
                throw new ArgumentException("At least one weekday rule is required.");

            // Validate all DTOs and reject duplicate weekdays
            var validatedRules = new List<ValidatedRule>();
            var weekdays = new HashSet<int>();

            foreach (var dto in dtos)
            {
                if (dto == null)
                    throw new ArgumentNullException(nameof(dtos), "Schedule entry cannot be null.");
                if (dto.SitterId != authenticatedSitterId)
                    throw new UnauthorizedAccessException("You can only manage your own availability.");

                var v = Validate(dto, authenticatedSitterId);

                if (!weekdays.Add(v.Weekday))
                    throw new ArgumentException(
                        $"Duplicate weekday {v.Weekday} in schedule request. Each weekday may appear only once.");

                validatedRules.Add(v);
            }

            EnsureSitterExists(authenticatedSitterId);

            // Validate schedule overlap against existing schedules.
            // All rules share EffectiveStart/EffectiveEnd; check against any existing
            // schedule period that overlaps this full period.
            var firstRule = validatedRules.First();

            // Acquire sitter-level application lock within a transaction.
            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    // Acquire app lock (tied to this transaction)
                    _db.Database.SqlQuery<int>(
                        "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = @p1, @LockOwner = @p2, @LockTimeout = @p3; SELECT @rc;",
                        new SqlParameter("@p0", SqlDbType.NVarChar, 100) { Value = $"SitterBooking:{authenticatedSitterId}" },
                        new SqlParameter("@p1", SqlDbType.NVarChar, 30) { Value = "Exclusive" },
                        new SqlParameter("@p2", SqlDbType.NVarChar, 30) { Value = "Transaction" },
                        new SqlParameter("@p3", SqlDbType.Int) { Value = 5000 })
                        .FirstOrDefault();

                    // Validate schedule overlap while holding the lock to prevent
                    // race conditions where another request inserts a conflicting
                    // schedule between the pre-check and the insert.
                    foreach (var v in validatedRules)
                    {
                        EnsureNoExactDuplicate(authenticatedSitterId, v, excludeRuleId: 0);
                        EnsureNoOverlap(authenticatedSitterId, v, excludeRuleId: 0);
                    }

                    var createdRules = new List<RecurringRuleDto>();

                    foreach (var v in validatedRules)
                    {
                        const string sql =
                            "INSERT INTO SitterRecurringRule " +
                            "(Sitter_ID, Weekday, StartTime, EndTime, EffectiveStart, EffectiveEnd, " +
                            " City, Latitude, Longitude, RadiusKm, HourlyRate, IsActive, IsDeleted, CreatedAt, UpdatedAt) " +
                            "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8, @p9, @p10, @p11, 0, SYSUTCDATETIME(), NULL); " +
                            "SELECT CAST(SCOPE_IDENTITY() AS int);";

                        int newId;
                        try
                        {
                            newId = _db.Database.SqlQuery<int>(sql, CreateInsertParams(v, authenticatedSitterId)).Single();
                        }
                        catch (Exception ex) when (IsDuplicateKeyError(ex))
                        {
                            transaction.Rollback();
                            throw new RecurringRuleConflictException(DuplicateScheduleMessage);
                        }

                        createdRules.Add(FindLive(newId, authenticatedSitterId));
                    }

                    transaction.Commit();
                    return createdRules;
                }
                catch
                {
                    transaction.Rollback();
                    throw;
                }
            }
        }

        // -- List --------------------------------------------------------------------

        public List<RecurringRuleDto> GetRules(int authenticatedSitterId)
        {
            EnsureFeatureEnabled();
            if (authenticatedSitterId <= 0)
                throw new UnauthorizedAccessException("Not authenticated.");
            return _db.Database.SqlQuery<RecurringRuleDto>(
                "SELECT " + RuleColumns + " FROM SitterRecurringRule " +
                "WHERE Sitter_ID = @p0 AND IsDeleted = 0 ORDER BY Weekday, StartTime",
                new SqlParameter("@p0", SqlDbType.Int) { Value = authenticatedSitterId })
                .ToList();
        }

        // -- Get one ----------------------------------------------------------------

        public RecurringRuleDto GetRule(int ruleId, int authenticatedSitterId)
        {
            EnsureFeatureEnabled();
            if (ruleId <= 0)
                throw new ArgumentException("Rule ID must be a positive integer.");
            if (authenticatedSitterId <= 0)
                throw new UnauthorizedAccessException("Not authenticated.");
            return FindLive(ruleId, authenticatedSitterId);
        }

        // -- Update ----------------------------------------------------------------

        public RecurringRuleDto Update(int ruleId, RecurringRuleRequestDto dto, int authenticatedSitterId)
        {
            EnsureFeatureEnabled();
            if (ruleId <= 0)
                throw new ArgumentException("Rule ID must be a positive integer.");
            var v = Validate(dto, authenticatedSitterId);
            if (FindLive(ruleId, authenticatedSitterId) == null)
                throw new KeyNotFoundException("Recurring rule not found.");
            EnsureNoExactDuplicate(authenticatedSitterId, v, excludeRuleId: ruleId);
            EnsureNoOverlap(authenticatedSitterId, v, excludeRuleId: ruleId);

            var parameters = new List<object>
            {
                new SqlParameter("@p0", SqlDbType.TinyInt) { Value = (byte)v.Weekday },
                new SqlParameter("@p1", SqlDbType.Time) { Value = v.StartTime },
                new SqlParameter("@p2", SqlDbType.Time) { Value = v.EndTime },
                new SqlParameter("@p3", SqlDbType.Date) { Value = v.EffectiveStart },
                new SqlParameter("@p4", SqlDbType.Date) { Value = v.EffectiveEnd },
                new SqlParameter("@p5", SqlDbType.NVarChar, 100) { Value = (object)v.City ?? DBNull.Value },
                new SqlParameter("@p6", SqlDbType.Float) { Value = (object)v.Latitude ?? DBNull.Value },
                new SqlParameter("@p7", SqlDbType.Float) { Value = (object)v.Longitude ?? DBNull.Value },
                new SqlParameter("@p8", SqlDbType.Float) { Value = (object)v.RadiusKm ?? DBNull.Value },
                DecimalParam("@p9", v.HourlyRate)
            };

            string sql;
            if (dto.IsActive.HasValue)
            {
                sql =
                    "UPDATE SitterRecurringRule SET Weekday = @p0, StartTime = @p1, EndTime = @p2, " +
                    "EffectiveStart = @p3, EffectiveEnd = @p4, City = @p5, Latitude = @p6, Longitude = @p7, " +
                    "RadiusKm = @p8, HourlyRate = @p9, IsActive = @p10, UpdatedAt = SYSUTCDATETIME() " +
                    "WHERE Rule_ID = @p11 AND Sitter_ID = @p12 AND IsDeleted = 0";
                parameters.Add(new SqlParameter("@p10", SqlDbType.Bit) { Value = v.IsActive });
                parameters.Add(new SqlParameter("@p11", SqlDbType.Int) { Value = ruleId });
                parameters.Add(new SqlParameter("@p12", SqlDbType.Int) { Value = authenticatedSitterId });
            }
            else
            {
                sql =
                    "UPDATE SitterRecurringRule SET Weekday = @p0, StartTime = @p1, EndTime = @p2, " +
                    "EffectiveStart = @p3, EffectiveEnd = @p4, City = @p5, Latitude = @p6, Longitude = @p7, " +
                    "RadiusKm = @p8, HourlyRate = @p9, UpdatedAt = SYSUTCDATETIME() " +
                    "WHERE Rule_ID = @p10 AND Sitter_ID = @p11 AND IsDeleted = 0";
                parameters.Add(new SqlParameter("@p10", SqlDbType.Int) { Value = ruleId });
                parameters.Add(new SqlParameter("@p11", SqlDbType.Int) { Value = authenticatedSitterId });
            }

            int rows;
            try
            {
                rows = _db.Database.ExecuteSqlCommand(sql, parameters.ToArray());
            }
            catch (Exception ex) when (IsDuplicateKeyError(ex))
            {
                throw new RecurringRuleConflictException(DuplicateScheduleMessage);
            }

            if (rows == 0)
                throw new KeyNotFoundException("Recurring rule not found.");

            return FindLive(ruleId, authenticatedSitterId);
        }

        // -- SetActive -------------------------------------------------------------

        public RecurringRuleDto SetActive(int ruleId, bool isActive, int authenticatedSitterId)
        {
            EnsureFeatureEnabled();
            if (ruleId <= 0)
                throw new ArgumentException("Rule ID must be a positive integer.");
            if (authenticatedSitterId <= 0)
                throw new UnauthorizedAccessException("Not authenticated.");

            int rows = _db.Database.ExecuteSqlCommand(
                "UPDATE SitterRecurringRule SET IsActive = @p0, UpdatedAt = SYSUTCDATETIME() " +
                "WHERE Rule_ID = @p1 AND Sitter_ID = @p2 AND IsDeleted = 0",
                new SqlParameter("@p0", SqlDbType.Bit) { Value = isActive },
                new SqlParameter("@p1", SqlDbType.Int) { Value = ruleId },
                new SqlParameter("@p2", SqlDbType.Int) { Value = authenticatedSitterId });

            if (rows == 0)
                throw new KeyNotFoundException("Recurring rule not found.");

            return FindLive(ruleId, authenticatedSitterId);
        }

        // -- Delete ----------------------------------------------------------------

        public bool Delete(int ruleId, int authenticatedSitterId)
        {
            EnsureFeatureEnabled();
            if (ruleId <= 0)
                throw new ArgumentException("Rule ID must be a positive integer.");
            int rows = _db.Database.ExecuteSqlCommand(
                "UPDATE SitterRecurringRule SET IsDeleted = 1, UpdatedAt = SYSUTCDATETIME() " +
                "WHERE Rule_ID = @p0 AND Sitter_ID = @p1 AND IsDeleted = 0",
                new SqlParameter("@p0", SqlDbType.Int) { Value = ruleId },
                new SqlParameter("@p1", SqlDbType.Int) { Value = authenticatedSitterId });
            if (rows == 0)
                throw new KeyNotFoundException("Recurring rule not found.");
            return true;
        }

        // -- FindLive ---------------------------------------------------------------

        private RecurringRuleDto FindLive(int ruleId, int sitterId)
        {
            return _db.Database.SqlQuery<RecurringRuleDto>(
                "SELECT " + RuleColumns + " FROM SitterRecurringRule " +
                "WHERE Rule_ID = @p0 AND Sitter_ID = @p1 AND IsDeleted = 0",
                new SqlParameter("@p0", SqlDbType.Int) { Value = ruleId },
                new SqlParameter("@p1", SqlDbType.Int) { Value = sitterId })
                .FirstOrDefault();
        }

        private void EnsureSitterExists(int sitterId)
        {
            int count = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM Babysitter WHERE Sitter_ID = @p0 AND IsDeleted = 0",
                new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId }).Single();
            if (count == 0)
                throw new KeyNotFoundException("Babysitter not found or inactive.");
        }

        // -- Helpers ----------------------------------------------------------------

        private static bool IsDuplicateKeyError(Exception ex)
        {
            var sqlEx = ex as SqlException;
            if (sqlEx != null && (sqlEx.Number == 2601 || sqlEx.Number == 2627))
                return true;
            return ex.InnerException != null && IsDuplicateKeyError(ex.InnerException);
        }

        private void EnsureNoOverlap(int sitterId, ValidatedRule v, int excludeRuleId)
        {
            const string sql =
                "SELECT CAST(Rule_ID AS int) AS RuleId, EffectiveStart, EffectiveEnd FROM SitterRecurringRule " +
                "WHERE Sitter_ID = @p0 AND IsDeleted = 0 AND Rule_ID <> @p5 " +
                "  AND Weekday = @p3 " +
                "  AND EffectiveStart <= @p1 AND EffectiveEnd >= @p2 " +
                "  AND StartTime < @p7 AND EndTime > @p6";

            var overlap = _db.Database.SqlQuery<RecurringRuleDto>(sql,
                new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                new SqlParameter("@p1", SqlDbType.Date) { Value = v.EffectiveEnd },
                new SqlParameter("@p2", SqlDbType.Date) { Value = v.EffectiveStart },
                new SqlParameter("@p3", SqlDbType.TinyInt) { Value = (byte)v.Weekday },
                new SqlParameter("@p5", SqlDbType.Int) { Value = excludeRuleId },
                new SqlParameter("@p6", SqlDbType.Time) { Value = v.StartTime },
                new SqlParameter("@p7", SqlDbType.Time) { Value = v.EndTime })
                .FirstOrDefault();

            if (overlap != null)
                throw new RecurringRuleConflictException(
                    "A recurring schedule already exists for this sitter during " +
                    overlap.EffectiveStart.ToString("yyyy-MM-dd") + " to " +
                    overlap.EffectiveEnd.ToString("yyyy-MM-dd") +
                    " (rule #" + overlap.RuleId + "). " +
                    "Schedule periods must not overlap.",
                    overlap.RuleId);
        }

        private void EnsureNoExactDuplicate(int sitterId, ValidatedRule v, int excludeRuleId)
        {
            const string sql =
                "SELECT TOP 1 CAST(Rule_ID AS int) AS RuleId, IsActive FROM SitterRecurringRule " +
                "WHERE Sitter_ID = @p0 AND Weekday = @p1 AND StartTime = @p2 AND EndTime = @p3 " +
                "  AND EffectiveStart = @p4 AND EffectiveEnd = @p5 AND IsDeleted = 0 AND Rule_ID <> @p6";

            var dup = _db.Database.SqlQuery<RecurringRuleDto>(sql,
                new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                new SqlParameter("@p1", SqlDbType.TinyInt) { Value = (byte)v.Weekday },
                new SqlParameter("@p2", SqlDbType.Time) { Value = v.StartTime },
                new SqlParameter("@p3", SqlDbType.Time) { Value = v.EndTime },
                new SqlParameter("@p4", SqlDbType.Date) { Value = v.EffectiveStart },
                new SqlParameter("@p5", SqlDbType.Date) { Value = v.EffectiveEnd },
                new SqlParameter("@p6", SqlDbType.Int) { Value = excludeRuleId })
                .FirstOrDefault();

            if (dup == null)
                return;

            if (!dup.IsActive)
                throw new RecurringRuleConflictException(
                    "An identical schedule already exists but is INACTIVE (rule #" + dup.RuleId + "). " +
                    "Review or reactivate that schedule instead of creating a new one.",
                    dup.RuleId);

            throw new RecurringRuleConflictException(
                DuplicateScheduleMessage, dup.RuleId);
        }

        private static ValidatedRule Validate(RecurringRuleRequestDto dto, int authenticatedSitterId)
        {
            if (dto == null)
                throw new ArgumentNullException(nameof(dto));
            if (dto.SitterId <= 0)
                throw new ArgumentException("Sitter ID must be a positive integer.");
            if (dto.SitterId != authenticatedSitterId)
                throw new UnauthorizedAccessException("You can only manage your own availability.");
            if (dto.Weekday < 0 || dto.Weekday > 6)
                throw new ArgumentException("Weekday must be between 0 (Sunday) and 6 (Saturday).");

            TimeSpan start;
            if (string.IsNullOrWhiteSpace(dto.StartTime) || !TimeSpan.TryParse(dto.StartTime.Trim(), out start))
                throw new ArgumentException("Invalid StartTime format: '" + dto.StartTime + "'. Expected HH:mm.");
            ValidateSqlTimeRange(start, "StartTime");

            TimeSpan end;
            if (string.IsNullOrWhiteSpace(dto.EndTime) || !TimeSpan.TryParse(dto.EndTime.Trim(), out end))
                throw new ArgumentException("Invalid EndTime format: '" + dto.EndTime + "'. Expected HH:mm.");
            ValidateSqlTimeRange(end, "EndTime");
            if (start >= end)
                throw new ArgumentException("StartTime must be earlier than EndTime.");

            var effectiveStart = dto.EffectiveStart?.Date ?? BookingConsistencyHelper.GetPakistanNow().Date;
            var effectiveEnd = dto.EffectiveEnd?.Date ?? IndefiniteEffectiveEnd;
            if (effectiveStart >= effectiveEnd)
                throw new ArgumentException("EffectiveStart must be earlier than EffectiveEnd.");

            if (dto.RadiusKm.HasValue && dto.RadiusKm <= 0)
                throw new ArgumentException("RadiusKm must be positive.");

            if (dto.HourlyRate.HasValue && dto.HourlyRate < 0)
                throw new ArgumentException("HourlyRate cannot be negative.");

            return new ValidatedRule
            {
                Weekday = dto.Weekday,
                StartTime = start,
                EndTime = end,
                EffectiveStart = effectiveStart,
                EffectiveEnd = effectiveEnd,
                City = dto.City,
                Latitude = dto.Latitude,
                Longitude = dto.Longitude,
                RadiusKm = dto.RadiusKm,
                HourlyRate = dto.HourlyRate,
                IsActive = dto.IsActive ?? true
            };
        }

        private static void ValidateSqlTimeRange(TimeSpan value, string fieldName)
        {
            if (value < TimeSpan.Zero || value > TimeSpan.FromTicks(863999999999L))
                throw new ArgumentException(fieldName + " is outside the valid time range (00:00:00 - 23:59:59.9999999).");
        }

        private static object[] CreateInsertParams(ValidatedRule v, int sitterId)
        {
            return new object[]
            {
                new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                new SqlParameter("@p1", SqlDbType.TinyInt) { Value = (byte)v.Weekday },
                new SqlParameter("@p2", SqlDbType.Time) { Value = v.StartTime },
                new SqlParameter("@p3", SqlDbType.Time) { Value = v.EndTime },
                new SqlParameter("@p4", SqlDbType.Date) { Value = v.EffectiveStart },
                new SqlParameter("@p5", SqlDbType.Date) { Value = v.EffectiveEnd },
                new SqlParameter("@p6", SqlDbType.NVarChar, 100) { Value = (object)v.City ?? DBNull.Value },
                new SqlParameter("@p7", SqlDbType.Float) { Value = (object)v.Latitude ?? DBNull.Value },
                new SqlParameter("@p8", SqlDbType.Float) { Value = (object)v.Longitude ?? DBNull.Value },
                new SqlParameter("@p9", SqlDbType.Float) { Value = (object)v.RadiusKm ?? DBNull.Value },
                DecimalParam("@p10", v.HourlyRate),
                new SqlParameter("@p11", SqlDbType.Bit) { Value = v.IsActive }
            };
        }

        private static SqlParameter DecimalParam(string name, decimal? value)
        {
            var p = new SqlParameter(name, SqlDbType.Decimal) { Precision = 10, Scale = 2 };
            p.Value = (object)value ?? DBNull.Value;
            return p;
        }

        private sealed class ValidatedRule
        {
            public int Weekday;
            public TimeSpan StartTime;
            public TimeSpan EndTime;
            public DateTime EffectiveStart;
            public DateTime EffectiveEnd;
            public string City;
            public double? Latitude;
            public double? Longitude;
            public double? RadiusKm;
            public decimal? HourlyRate;
            public bool IsActive;
        }

        public void Dispose()
        {
            if (_ownsContext)
                _db.Dispose();
        }
    }
}
