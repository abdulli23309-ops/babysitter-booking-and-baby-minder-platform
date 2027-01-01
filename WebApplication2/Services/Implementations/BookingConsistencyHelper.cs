using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.SqlServer;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.DTOs;
using WebApplication2.Enums;
using WebApplication2.Infrastructure;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class BookingConsistencyHelper : IBookingConsistency, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly IAvailabilityEvaluator _evaluator;

        /// <summary>
        /// Pakistan Standard Time (UTC+05:00). Pakistan does not observe DST.
        /// </summary>
        private static readonly TimeZoneInfo PakistanTz = TimeZoneInfo.FindSystemTimeZoneById("Pakistan Standard Time");

        /// <summary>
        /// Injectable clock. Defaults to current Pakistan local time.
        /// Tests can override this to simulate a specific date/time.
        /// </summary>
        public static Func<DateTime> NowProvider { get; set; } =
            () => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PakistanTz);

        /// <summary>
        /// Current date/time in Pakistan local time.
        /// </summary>
        public static DateTime GetPakistanNow() => NowProvider();

        public BookingConsistencyHelper(BabySitterBooking_and_BabyMinderEntities db)
            : this(db, new AvailabilityEvaluator(db, ownsContext: false, featureEnabledOverride: null))
        {
        }

        public BookingConsistencyHelper(
            BabySitterBooking_and_BabyMinderEntities db,
            IAvailabilityEvaluator evaluator)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _evaluator = evaluator;
        }

        public int AcquireSitterBookingLock(int sitterId)
        {
            return _db.Database.SqlQuery<int>(
                "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = @p1, @LockOwner = @p2, @LockTimeout = @p3; SELECT @rc;",
                new SqlParameter("@p0", SqlDbType.NVarChar, 100) { Value = $"SitterBooking:{sitterId}" },
                new SqlParameter("@p1", SqlDbType.NVarChar, 30) { Value = "Exclusive" },
                new SqlParameter("@p2", SqlDbType.NVarChar, 30) { Value = "Transaction" },
                new SqlParameter("@p3", SqlDbType.Int) { Value = 5000 })
                .FirstOrDefault();
        }

        public void ValidateSingleDayAvailability(
            int sitterId, DateTime jobDate, TimeSpan startTime, TimeSpan endTime, List<int> requiredSlotIds, string city = null, int? excludeJobId = null)
        {
            // --- Past-date rejection ---
            var now = GetPakistanNow();
            var today = now.Date;
            if (jobDate.Date < today)
                throw new InvalidOperationException(
                    $"Cannot book for {jobDate:yyyy-MM-dd} - this date has already passed.");
            if (jobDate.Date == today && endTime <= now.TimeOfDay)
                throw new InvalidOperationException(
                    $"Cannot book for {jobDate:yyyy-MM-dd} at {endTime:hh\\:mm} - this time has already passed.");

            if (requiredSlotIds == null || !requiredSlotIds.Any())
                throw new InvalidOperationException("A booking must contain at least one time slot.");

            requiredSlotIds = requiredSlotIds.Distinct().ToList();
            var sitter = _db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (sitter == null)
                throw new KeyNotFoundException("Sitter not found.");
            if (SitterEligibilityHelper.IsSitterPaused(sitter.AvailabilityStatus))
                throw new InvalidOperationException("This babysitter has paused their availability and is not accepting new bookings.");

            var effective = _evaluator?.GetEffectiveSlots(sitterId, jobDate.Date, city);

            if (effective == null ||
                !requiredSlotIds.All(id => effective.EffectiveSlotIds.Contains(id)))
            {
                throw new InvalidOperationException(
                    $"Sitter {sitter.FullName} is not available on {jobDate:yyyy-MM-dd} for the requested time.");
            }

            if (HasConflict(sitterId, jobDate, requiredSlotIds, excludeJobId))
            {
                throw new InvalidOperationException(
                    $"Sitter {sitter.FullName} already has a conflicting booking on {jobDate:yyyy-MM-dd}.");
            }
        }

        private sealed class JobGeoRow
        {
            public double? Latitude { get; set; }
            public double? Longitude { get; set; }
        }

        private string ResolveEffectiveCityFilterAndEnforceRadius(int sitterId, int? geoSourceJobId, string city)
        {
            if (!geoSourceJobId.HasValue || geoSourceJobId.Value <= 0)
                return city;

            var coords = _db.Database.SqlQuery<JobGeoRow>(
                "SELECT Latitude, Longitude FROM dbo.Job WHERE Job_ID = @p0 AND IsDeleted = 0",
                new SqlParameter("@p0", SqlDbType.Int) { Value = geoSourceJobId.Value })
                .FirstOrDefault();

            if (coords == null || (!coords.Latitude.HasValue && !coords.Longitude.HasValue))
                return city;

            if (!coords.Latitude.HasValue || !coords.Longitude.HasValue)
                throw new InvalidOperationException("Booking location coordinates are incomplete and cannot be validated.");

            double lat = coords.Latitude.Value;
            double lng = coords.Longitude.Value;
            if (double.IsNaN(lat) || double.IsInfinity(lat) || lat < -90.0 || lat > 90.0 ||
                double.IsNaN(lng) || double.IsInfinity(lng) || lng < -180.0 || lng > 180.0)
            {
                throw new InvalidOperationException("Booking location coordinates are invalid and cannot be validated.");
            }

            var wa = SitterWorkAreaHelper.GetWorkArea(_db, sitterId);
            if (wa != null && wa.HasWorkArea && wa.Latitude.HasValue && wa.Longitude.HasValue && wa.RadiusKm.HasValue)
            {
                double distanceKm = GeoHelper.HaversineDistanceKm(lat, lng, wa.Latitude.Value, wa.Longitude.Value);
                if (distanceKm > wa.RadiusKm.Value)
                {
                    var sitter = _db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
                    string sitterName = sitter != null ? sitter.FullName : "This sitter";
                    throw new InvalidOperationException(
                        $"Your selected location is {distanceKm:F1} km away, which is outside {sitterName}'s service radius of {wa.RadiusKm.Value:F1} km.");
                }
            }

            return null;
        }

        public void ValidateJobAvailability(int sitterId, DateTime? jobDate, List<int> requiredSlotIds, string city = null, int? excludeJobId = null, int? geoSourceJobId = null)
        {
            if (!jobDate.HasValue)
                throw new InvalidOperationException("Booking date is required.");
            if (requiredSlotIds == null || !requiredSlotIds.Any())
                throw new InvalidOperationException("A booking must contain at least one time slot.");

            var slots = _db.TimeSlots
                .Where(s => !s.IsDeleted && requiredSlotIds.Contains(s.Slot_ID) &&
                            s.StartTime.HasValue && s.EndTime.HasValue)
                .Select(s => new { s.Slot_ID, s.StartTime, s.EndTime })
                .ToList();
            var uniqueSlotIds = requiredSlotIds.Distinct().ToList();
            if (slots.Select(s => s.Slot_ID).Distinct().Count() != uniqueSlotIds.Count)
                throw new InvalidOperationException("Booking contains an invalid time slot.");

            string effectiveCityFilter = ResolveEffectiveCityFilterAndEnforceRadius(sitterId, geoSourceJobId, city);

            ValidateSingleDayAvailability(
                sitterId,
                jobDate.Value.Date,
                slots.Min(s => s.StartTime.Value),
                slots.Max(s => s.EndTime.Value),
                uniqueSlotIds,
                effectiveCityFilter,
                excludeJobId);
        }

        public bool HasConflict(int sitterId, DateTime? jobDate, List<int> requiredSlotIds)
        {
            return HasConflict(sitterId, jobDate, requiredSlotIds, null);
        }

        public bool HasConflict(int sitterId, DateTime? jobDate, List<int> requiredSlotIds, int? excludeJobId)
        {
            if (!jobDate.HasValue || requiredSlotIds == null || !requiredSlotIds.Any())
                return false;

            // Half-open interval overlap: slots directly represent the requested hours.
            // Adjacent bookings (e.g. 10-2 and 2-5) have disjoint slot sets and do NOT conflict.
            var conflictSlots = requiredSlotIds.Distinct().ToList();
            var dateOnly = jobDate.Value.Date;

            string assignedStatus = JobStatus.Assigned.ToDisplayString();
            string inProgressStatus = JobStatus.InProgress.ToDisplayString();
            string arrivedStatus = JobStatus.SitterArrived.ToDisplayString();

            // 1. Direct assigned jobs
            bool hasAssignedConflict = _db.Jobs.Any(j =>
                !j.IsDeleted &&
                (excludeJobId == null || j.Job_ID != excludeJobId.Value) &&
                j.AssignedSitter_ID == sitterId &&
                j.Status != "Cancelled" &&
                (j.Status == assignedStatus || j.Status == inProgressStatus || j.Status == arrivedStatus) &&
                DbFunctions.TruncateTime(j.JobDate) == DbFunctions.TruncateTime(dateOnly) &&
                _db.JobTimeSlots.Any(js =>
                    js.Job_ID == j.Job_ID &&
                    js.Slot_ID.HasValue &&
                    conflictSlots.Contains(js.Slot_ID.Value)));

            if (hasAssignedConflict) return true;

            // 2. Confirmed accepted invitations
            string slotInList = string.Join(",", conflictSlots);
            string sql =
                "SELECT COUNT(*) FROM JobInvitation i " +
                "INNER JOIN Job j ON j.Job_ID = i.Job_ID " +
                "INNER JOIN JobTimeSlot jts ON jts.Job_ID = j.Job_ID " +
                "WHERE i.Sitter_ID = @p0 AND i.Status = 'Accepted' " +
                "  AND j.IsDeleted = 0 AND j.Status <> 'Cancelled' " +
                "  AND CAST(j.JobDate AS DATE) = @p1 " +
                "  AND (@p2 IS NULL OR j.Job_ID <> @p2) " +
                "  AND jts.Slot_ID IN (" + slotInList + ")";

            int acceptedConflictCount = _db.Database.SqlQuery<int>(
                sql,
                new SqlParameter("@p0", sitterId),
                new SqlParameter("@p1", dateOnly),
                new SqlParameter("@p2", (object)excludeJobId ?? DBNull.Value)).FirstOrDefault();

            if (acceptedConflictCount > 0)
                return true;

            // 3. Accepted booking time-extension overlap check (when JobExtensionRequest table exists)
            if (JobExtensionHelper.HasExtensionTable(_db))
            {
                var reqTimes = _db.TimeSlots
                    .Where(ts => !ts.IsDeleted && conflictSlots.Contains(ts.Slot_ID) && ts.StartTime.HasValue && ts.EndTime.HasValue)
                    .Select(ts => new { Start = ts.StartTime.Value, End = ts.EndTime.Value })
                    .ToList();
                if (reqTimes.Any())
                {
                    DateTime reqStart = dateOnly.Add(reqTimes.Min(x => x.Start));
                    DateTime reqEnd = dateOnly.Add(reqTimes.Max(x => x.End));
                    int extOverlap = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.JobExtensionRequest jer
                          INNER JOIN dbo.Job j ON j.Job_ID = jer.Job_ID
                          WHERE jer.Sitter_ID = @p0
                            AND jer.Status = 'Accepted'
                            AND jer.IsDeleted = 0
                            AND j.IsDeleted = 0
                            AND j.Status IN (@p1, @p2, @p3)
                            AND CAST(j.JobDate AS DATE) = @p4
                            AND (@p5 IS NULL OR j.Job_ID <> @p5)
                            AND jer.PreviousEndAt < @p6
                            AND jer.ProposedEndAt > @p7",
                        new SqlParameter("@p0", sitterId),
                        new SqlParameter("@p1", assignedStatus),
                        new SqlParameter("@p2", inProgressStatus),
                        new SqlParameter("@p3", arrivedStatus),
                        new SqlParameter("@p4", dateOnly),
                        new SqlParameter("@p5", (object)excludeJobId ?? DBNull.Value),
                        new SqlParameter("@p6", reqEnd),
                        new SqlParameter("@p7", reqStart)).FirstOrDefault();
                    if (extOverlap > 0)
                        return true;
                }
            }

            return false;
        }

        public string FindSeriesConflictDate(int sitterId, int seriesId, int excludeJobId)
        {
            string openStatus = JobStatus.Open.ToDisplayString();
            var siblings = _db.Jobs
                .Where(j => j.JobSeries_ID == seriesId && !j.IsDeleted &&
                            j.Status == openStatus && j.Job_ID != excludeJobId)
                .Select(j => new { j.Job_ID, j.JobDate })
                .ToList();

            if (siblings.Count == 0) return null;

            var jobIds = siblings.Select(j => j.Job_ID).ToList();
            var slotByJob = new Dictionary<int, List<int>>();
            var slotRows = _db.JobTimeSlots
                .Where(js => js.Job_ID.HasValue && jobIds.Contains(js.Job_ID.Value) && js.Slot_ID.HasValue)
                .ToList();
            foreach (var row in slotRows)
            {
                int key = row.Job_ID.Value;
                if (!slotByJob.ContainsKey(key)) slotByJob[key] = new List<int>();
                slotByJob[key].Add(row.Slot_ID.Value);
            }

            foreach (var s in siblings)
            {
                List<int> slots;
                if (!slotByJob.TryGetValue(s.Job_ID, out slots)) slots = new List<int>();
                if (HasConflict(sitterId, s.JobDate, slots, s.Job_ID))
                    return s.JobDate.ToString("ddd, dd MMM yyyy");
            }

            return null;
        }

        public void ValidateSeriesAvailability(
            int sitterId, DateTime seriesStart, DateTime seriesEnd,
            List<DateTime> occurrenceDates, TimeSpan startTime, TimeSpan endTime, List<int> requiredSlotIds, string city = null)
        {
            // --- Past-date rejection for series ---
            var now = GetPakistanNow();
            var today = now.Date;
            if (seriesStart < today)
                throw new InvalidOperationException(
                    $"Cannot create a recurring series starting {seriesStart:yyyy-MM-dd} - this date has already passed.");
            foreach (var occurrenceDate in occurrenceDates)
            {
                if (occurrenceDate.Date < today)
                    throw new InvalidOperationException(
                        $"Cannot create a recurring occurrence on {occurrenceDate:yyyy-MM-dd} - this date has already passed.");
                if (occurrenceDate.Date == today && endTime <= now.TimeOfDay)
                    throw new InvalidOperationException(
                        $"Cannot create a recurring occurrence on {occurrenceDate:yyyy-MM-dd} at {endTime:hh\\:mm} - this time has already passed.");
            }

            requiredSlotIds = (requiredSlotIds ?? new List<int>()).Distinct().ToList();
            if (!requiredSlotIds.Any())
                throw new InvalidOperationException("A booking must contain at least one time slot.");
            var sitter = _db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (sitter == null)
                throw new KeyNotFoundException("Sitter not found.");
            if (SitterEligibilityHelper.IsSitterPaused(sitter.AvailabilityStatus))
                throw new InvalidOperationException("This babysitter has paused their availability and is not accepting new bookings.");

            foreach (var occurrenceDate in occurrenceDates)
            {
                var effective = _evaluator?.GetEffectiveSlots(sitterId, occurrenceDate.Date, city);

                if (effective == null ||
                    !requiredSlotIds.All(id => effective.EffectiveSlotIds.Contains(id)))
                {
                    throw new InvalidOperationException(
                        $"Sitter {sitter.FullName} is not available on {occurrenceDate:yyyy-MM-dd} for the requested time.");
                }

                if (HasConflict(sitterId, occurrenceDate, requiredSlotIds))
                {
                    throw new InvalidOperationException(
                        $"Sitter {sitter.FullName} already has a conflicting booking on {occurrenceDate:yyyy-MM-dd}.");
                }
            }
        }

        public void Dispose()
        {
            // Helper does NOT own the DbContext - never dispose it.
        }
    }
}
