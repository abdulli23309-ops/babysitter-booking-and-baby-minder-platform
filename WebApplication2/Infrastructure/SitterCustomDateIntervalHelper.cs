using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class SitterCustomDateIntervalDto
    {
        public int IntervalId { get; set; }
        public int SitterId { get; set; }
        public string AvailableDate { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
        public decimal? HourlyRate { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class SaveCustomDateIntervalRequestDto
    {
        public int? IntervalId { get; set; }
        public string AvailableDate { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
        public decimal? HourlyRate { get; set; }
    }

    public class SaveUpcomingDayAvailabilityRequestDto
    {
        public string Weekday { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
        public decimal? HourlyRate { get; set; }
    }

    internal class SitterCustomDateIntervalRow
    {
        public int Interval_ID { get; set; }
        public int Sitter_ID { get; set; }
        public DateTime AvailableDate { get; set; }
        public TimeSpan StartTime { get; set; }
        public TimeSpan EndTime { get; set; }
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
        public decimal? HourlyRate { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// Additive helper for individual date-specific availability intervals stored in
    /// dbo.SitterCustomDateInterval without modifying Model1.edmx.
    /// Keeps custom single-day intervals completely separate from SitterRecurringRule.
    /// </summary>
    public static class SitterCustomDateIntervalHelper
    {
        /// <summary>
        /// Resolves a weekday name (e.g. "Saturday", "Sunday") to its next upcoming
        /// calendar date relative to <paramref name="nowLocal"/>.
        /// Same-day selection is allowed only when the interval end time has not yet passed;
        /// otherwise it advances by 7 days to the next occurrence.
        /// </summary>
        public static DateTime ResolveNextUpcomingDate(string weekdayName, DateTime nowLocal, TimeSpan? endTime = null)
        {
            if (string.IsNullOrWhiteSpace(weekdayName) ||
                !Enum.TryParse<DayOfWeek>(weekdayName.Trim(), ignoreCase: true, out var target))
            {
                throw new ArgumentException($"Invalid weekday name: '{weekdayName}'.");
            }

            int todayDow = (int)nowLocal.DayOfWeek;
            int targetDow = (int)target;
            int delta = (targetDow - todayDow + 7) % 7;

            if (delta == 0 && endTime.HasValue && endTime.Value <= nowLocal.TimeOfDay)
            {
                delta = 7;
            }

            return nowLocal.Date.AddDays(delta);
        }

        public static bool TryParseTime(string raw, out TimeSpan time)
        {
            time = default(TimeSpan);
            if (string.IsNullOrWhiteSpace(raw)) return false;
            return TimeSpan.TryParse(raw.Trim(), CultureInfo.InvariantCulture, out time)
                   && time >= TimeSpan.Zero
                   && time < TimeSpan.FromDays(1);
        }

        public static List<SitterCustomDateIntervalDto> GetIntervals(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            DateTime? fromDate = null,
            DateTime? toDate = null)
        {
            if (db == null || sitterId <= 0)
                return new List<SitterCustomDateIntervalDto>();

            try
            {
                var sql = @"SELECT Interval_ID, Sitter_ID, AvailableDate, StartTime, EndTime,
                                   City, Latitude, Longitude, RadiusKm, HourlyRate, CreatedAtUtc
                            FROM dbo.SitterCustomDateInterval
                            WHERE Sitter_ID = @p0 AND IsDeleted = 0";
                var args = new List<object> { new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId } };
                int idx = 1;
                if (fromDate.HasValue)
                {
                    sql += $" AND AvailableDate >= @p{idx}";
                    args.Add(new SqlParameter($"@p{idx}", SqlDbType.Date) { Value = fromDate.Value.Date });
                    idx++;
                }
                if (toDate.HasValue)
                {
                    sql += $" AND AvailableDate <= @p{idx}";
                    args.Add(new SqlParameter($"@p{idx}", SqlDbType.Date) { Value = toDate.Value.Date });
                }
                sql += " ORDER BY AvailableDate, StartTime";

                var rows = db.Database.SqlQuery<SitterCustomDateIntervalRow>(sql, args.ToArray()).ToList();
                return rows.Select(MapDto).ToList();
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return new List<SitterCustomDateIntervalDto>();
            }
        }

        public static SitterCustomDateIntervalDto SaveInterval(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            SaveCustomDateIntervalRequestDto dto)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (sitterId <= 0) throw new ArgumentException("Valid sitter ID is required.");
            if (dto == null) throw new ArgumentNullException(nameof(dto));

            if (!SitterDayOffHelper.TryParseDateOnly(dto.AvailableDate, out var availableDate))
                throw new ArgumentException("A valid 'availableDate' in yyyy-MM-dd format is required.");
            var todayLocal = WebApplication2.Services.Implementations.BookingConsistencyHelper.GetPakistanNow().Date;
            if (availableDate.Date < todayLocal)
                throw new ArgumentException($"Cannot save one-time availability for past date {availableDate:yyyy-MM-dd}.");
            if (!TryParseTime(dto.StartTime, out var startTime))
                throw new ArgumentException("A valid 'startTime' in HH:mm format is required.");
            if (!TryParseTime(dto.EndTime, out var endTime))
                throw new ArgumentException("A valid 'endTime' in HH:mm format is required.");
            if (endTime <= startTime)
                throw new ArgumentException("End time must be later than start time.");
            if (dto.RadiusKm.HasValue && (dto.RadiusKm.Value <= 0 || dto.RadiusKm.Value > 100))
                throw new ArgumentException("RadiusKm must be between 0.1 and 100.");
            if (dto.HourlyRate.HasValue && dto.HourlyRate.Value < 0)
                throw new ArgumentException("HourlyRate cannot be negative.");

            // Acquire per-sitter transaction app lock to prevent concurrent duplicate/overlapping inserts
            // without requiring any schema change or Model1.edmx modification.
            int excludeId = dto.IntervalId.HasValue && dto.IntervalId.Value > 0 ? dto.IntervalId.Value : 0;
            using (var tx = db.Database.BeginTransaction())
            {
                db.Database.SqlQuery<int>(
                    "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = @p1, @LockOwner = @p2, @LockTimeout = @p3; SELECT @rc;",
                    new SqlParameter("@p0", SqlDbType.NVarChar, 100) { Value = $"SitterCustomDate:{sitterId}" },
                    new SqlParameter("@p1", SqlDbType.NVarChar, 30) { Value = "Exclusive" },
                    new SqlParameter("@p2", SqlDbType.NVarChar, 30) { Value = "Transaction" },
                    new SqlParameter("@p3", SqlDbType.Int) { Value = 5000 }).FirstOrDefault();

                int overlaps = db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1) FROM dbo.SitterCustomDateInterval
                      WHERE Sitter_ID = @p0
                        AND AvailableDate = @p1
                        AND IsDeleted = 0
                        AND Interval_ID <> @p2
                        AND StartTime < @p3
                        AND EndTime > @p4",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                    new SqlParameter("@p1", SqlDbType.Date) { Value = availableDate.Date },
                    new SqlParameter("@p2", SqlDbType.Int) { Value = excludeId },
                    new SqlParameter("@p3", SqlDbType.Time) { Value = endTime },
                    new SqlParameter("@p4", SqlDbType.Time) { Value = startTime }).FirstOrDefault();

                if (overlaps > 0)
                {
                    tx.Rollback();
                    throw new InvalidOperationException("This time interval overlaps an existing individual-date entry for this date.");
                }

                int intervalId;
                if (excludeId > 0)
                {
                    int affected = db.Database.ExecuteSqlCommand(
                        @"UPDATE dbo.SitterCustomDateInterval
                          SET AvailableDate = @p0, StartTime = @p1, EndTime = @p2,
                              City = @p3, Latitude = @p4, Longitude = @p5,
                              RadiusKm = @p6, HourlyRate = @p7, UpdatedAtUtc = SYSUTCDATETIME()
                          WHERE Interval_ID = @p8 AND Sitter_ID = @p9 AND IsDeleted = 0",
                        new SqlParameter("@p0", SqlDbType.Date) { Value = availableDate.Date },
                        new SqlParameter("@p1", SqlDbType.Time) { Value = startTime },
                        new SqlParameter("@p2", SqlDbType.Time) { Value = endTime },
                        new SqlParameter("@p3", SqlDbType.NVarChar, 200) { Value = (object)dto.City?.Trim() ?? DBNull.Value },
                        new SqlParameter("@p4", SqlDbType.Float) { Value = (object)dto.Latitude ?? DBNull.Value },
                        new SqlParameter("@p5", SqlDbType.Float) { Value = (object)dto.Longitude ?? DBNull.Value },
                        new SqlParameter("@p6", SqlDbType.Float) { Value = (object)dto.RadiusKm ?? DBNull.Value },
                        new SqlParameter("@p7", SqlDbType.Decimal) { Value = (object)dto.HourlyRate ?? DBNull.Value },
                        new SqlParameter("@p8", SqlDbType.Int) { Value = excludeId },
                        new SqlParameter("@p9", SqlDbType.Int) { Value = sitterId });

                    if (affected == 0)
                    {
                        tx.Rollback();
                        throw new KeyNotFoundException($"Individual-date availability {excludeId} not found.");
                    }
                    intervalId = excludeId;
                }
                else
                {
                    intervalId = db.Database.SqlQuery<int>(
                        @"INSERT INTO dbo.SitterCustomDateInterval
                            (Sitter_ID, AvailableDate, StartTime, EndTime, City, Latitude, Longitude, RadiusKm, HourlyRate)
                          VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7, @p8);
                          SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                        new SqlParameter("@p1", SqlDbType.Date) { Value = availableDate.Date },
                        new SqlParameter("@p2", SqlDbType.Time) { Value = startTime },
                        new SqlParameter("@p3", SqlDbType.Time) { Value = endTime },
                        new SqlParameter("@p4", SqlDbType.NVarChar, 200) { Value = (object)dto.City?.Trim() ?? DBNull.Value },
                        new SqlParameter("@p5", SqlDbType.Float) { Value = (object)dto.Latitude ?? DBNull.Value },
                        new SqlParameter("@p6", SqlDbType.Float) { Value = (object)dto.Longitude ?? DBNull.Value },
                        new SqlParameter("@p7", SqlDbType.Float) { Value = (object)dto.RadiusKm ?? DBNull.Value },
                        new SqlParameter("@p8", SqlDbType.Decimal) { Value = (object)dto.HourlyRate ?? DBNull.Value }).First();
                }

                var saved = db.Database.SqlQuery<SitterCustomDateIntervalRow>(
                    @"SELECT Interval_ID, Sitter_ID, AvailableDate, StartTime, EndTime,
                             City, Latitude, Longitude, RadiusKm, HourlyRate, CreatedAtUtc
                      FROM dbo.SitterCustomDateInterval
                      WHERE Interval_ID = @p0 AND Sitter_ID = @p1",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = intervalId },
                    new SqlParameter("@p1", SqlDbType.Int) { Value = sitterId }).First();

                tx.Commit();
                return MapDto(saved);
            }
        }

        public static bool DeleteInterval(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int intervalId)
        {
            if (db == null || sitterId <= 0 || intervalId <= 0)
                return false;

            try
            {
                int affected = db.Database.ExecuteSqlCommand(
                    @"UPDATE dbo.SitterCustomDateInterval
                      SET IsDeleted = 1, UpdatedAtUtc = SYSUTCDATETIME()
                      WHERE Interval_ID = @p0 AND Sitter_ID = @p1 AND IsDeleted = 0",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = intervalId },
                    new SqlParameter("@p1", SqlDbType.Int) { Value = sitterId });
                return affected > 0;
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return false;
            }
        }

        private static SitterCustomDateIntervalDto MapDto(SitterCustomDateIntervalRow r) => new SitterCustomDateIntervalDto
        {
            IntervalId = r.Interval_ID,
            SitterId = r.Sitter_ID,
            AvailableDate = r.AvailableDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            StartTime = r.StartTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            EndTime = r.EndTime.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            City = r.City,
            Latitude = r.Latitude,
            Longitude = r.Longitude,
            RadiusKm = r.RadiusKm,
            HourlyRate = r.HourlyRate,
            CreatedAtUtc = r.CreatedAtUtc
        };
    }
}
