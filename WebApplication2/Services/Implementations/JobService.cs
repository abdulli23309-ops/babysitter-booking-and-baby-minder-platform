using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Data.Entity;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using WebApplication2.DTOs;
using WebApplication2.Enums;
using WebApplication2.Infrastructure;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class JobService : IJobService, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        private readonly INotificationService _notificationService;
        private readonly IJobSeriesRepository _seriesRepo;
        private readonly IBookingConsistency _consistency;
        private readonly IAvailabilityEvaluator _evaluator;

        public JobService() : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true, notificationService: null, consistency: null, evaluator: null)
        {
        }

        public JobService(BabySitterBooking_and_BabyMinderEntities db, bool ownsContext = false, INotificationService notificationService = null, IBookingConsistency consistency = null, IAvailabilityEvaluator evaluator = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
            _notificationService = notificationService ?? new NotificationService();
            // Phase 1A: shares the SAME context so JobSeries writes enlist in the
            // caller's transaction (the repository never opens its own context).
            _seriesRepo = new JobSeriesRepository(_db);
            _evaluator = evaluator ?? new AvailabilityEvaluator(_db, ownsContext: false);
            _consistency = consistency ?? new BookingConsistencyHelper(_db, _evaluator);
        }

        /// <summary>
        /// Phase 1B/G1: raw-SQL notification on the CALLER'S context so it joins
        /// the ambient transaction (same pattern as the series-create path and
        /// JobInvitationService.InsertNotification). NotificationService's
        /// separate per-call context is NOT used inside transactional flows.
        /// </summary>
        private void InsertNotification(int userId, string userRole, string message, string type)
        {
            _db.Database.ExecuteSqlCommand(
                "INSERT INTO Notification (UserID, UserRole, Message, IsRead, CreatedAt, Type, IsDeleted) " +
                "VALUES (@p0, @p1, @p2, 0, GETDATE(), @p3, 0)",
                userId, userRole, message, type);
        }

        /// <summary>
        /// Resolves the sitter's hourly rate for a specific date: prefers the rate the sitter
        /// set on the availability screen for that date, falling back to the signup default.
        /// Mirrors MatchingService.ResolveRate.
        /// </summary>
        private decimal ResolveRateForDate(Babysitter s, DateTime date)
        {
            var row = _db.SitterAvailabilities
                .Where(a => a.Sitter_ID == s.Sitter_ID
                         && !a.IsDeleted
                         && a.AvailableDate == date
                         && a.HourlyRate != null)
                .OrderByDescending(a => a.Availability_ID)
                .FirstOrDefault();

            if (row != null && row.HourlyRate.HasValue && row.HourlyRate.Value > 0)
                return row.HourlyRate.Value;

            return s.HourlyRate ?? 0;
        }

        /// <summary>
        private static bool HasValidGeoCoordinates(double? latitude, double? longitude)
        {
            if (!latitude.HasValue && !longitude.HasValue)
                return false;

            if (!latitude.HasValue || !longitude.HasValue)
                return false;

            double lat = latitude.Value;
            double lng = longitude.Value;
            if (double.IsNaN(lat) || double.IsInfinity(lat) || lat < -90.0 || lat > 90.0)
                throw new ArgumentException("Latitude must be a valid number between -90 and 90.");
            if (double.IsNaN(lng) || double.IsInfinity(lng) || lng < -180.0 || lng > 180.0)
                throw new ArgumentException("Longitude must be a valid number between -180 and 180.");

            return true;
        }

        /// <summary>
        /// Enforces the sitter's authoritative work-area radius using the same
        /// Haversine calculation and inclusive boundary (distance &lt;= radius)
        /// as MatchingService.SearchSitters. Never trusts client-provided
        /// distance or radius values.
        /// </summary>
        private void ValidateBookingGeoRadius(Babysitter sitter, double parentLat, double parentLng)
        {
            var wa = SitterWorkAreaHelper.GetWorkArea(_db, sitter.Sitter_ID);
            if (wa != null && wa.HasWorkArea && wa.Latitude.HasValue && wa.Longitude.HasValue && wa.RadiusKm.HasValue)
            {
                double distanceKm = GeoHelper.HaversineDistanceKm(
                    parentLat, parentLng, wa.Latitude.Value, wa.Longitude.Value);
                if (distanceKm > wa.RadiusKm.Value)
                {
                    throw new InvalidOperationException(
                        $"Your selected location is {distanceKm:F1} km away, which is outside {sitter.FullName}'s service radius of {wa.RadiusKm.Value:F1} km.");
                }
            }
        }

        /// <summary>
        /// Revalidates availability for every occurrence in a recurring series before
        /// any materialization occurs. Delegates to IBookingConsistency/IAvailabilityEvaluator.
        /// When geographic coordinates are present, matches MatchingService parity by
        /// enforcing the sitter's authoritative work-area radius instead of strict
        /// recurring-rule city substring matching.
        /// </summary>
        private void ValidateSeriesAvailability(
            CreateJobDto dto, Babysitter sitter, DateTime seriesStart, DateTime seriesEnd,
            HashSet<DayOfWeek> wantedDays, TimeSpan startTime, TimeSpan endTime, List<int> requiredSlotIds)
        {
            var dates = new List<DateTime>();
            for (var d = seriesStart; d <= seriesEnd; d = d.AddDays(1))
            {
                if (wantedDays.Contains(d.DayOfWeek))
                {
                    dates.Add(d);
                }
            }

            bool hasGeo = HasValidGeoCoordinates(dto.Latitude, dto.Longitude);
            if (hasGeo)
            {
                ValidateBookingGeoRadius(sitter, dto.Latitude.Value, dto.Longitude.Value);
            }

            _consistency.ValidateSeriesAvailability(
                sitter.Sitter_ID,
                seriesStart,
                seriesEnd,
                dates,
                startTime,
                endTime,
                requiredSlotIds,
                hasGeo ? null : dto.City);
        }

        /// <summary>
        /// Acquires an exclusive application lock for a sitter's booking, scoped to the current
        /// transaction. Uses sp_getapplock with LockOwner = 'Transaction'.
        /// </summary>
        private int AcquireSitterBookingLock(int sitterId)
        {
            return _consistency.AcquireSitterBookingLock(sitterId);
        }

        /// <summary>
        /// Validates availability for a single-day booking. Delegates to IBookingConsistency/IAvailabilityEvaluator.
        /// When geographic coordinates are present, matches MatchingService parity by
        /// enforcing the sitter's authoritative work-area radius instead of strict
        /// recurring-rule city substring matching.
        /// </summary>
        private void ValidateSingleDayAvailability(
            CreateJobDto dto, Babysitter sitter, DateTime seriesStart,
            TimeSpan startTime, TimeSpan endTime, List<int> requiredSlotIds)
        {
            bool hasGeo = HasValidGeoCoordinates(dto.Latitude, dto.Longitude);
            if (hasGeo)
            {
                ValidateBookingGeoRadius(sitter, dto.Latitude.Value, dto.Longitude.Value);
            }

            _consistency.ValidateSingleDayAvailability(
                sitter.Sitter_ID,
                seriesStart,
                startTime,
                endTime,
                requiredSlotIds,
                hasGeo ? null : dto.City);
        }

        /// Phase 8c — total Payment across COMPLETED days in a series.
        ///
        /// The context is passed in rather than using the injected _db, because
        /// GetJobById opens its own short-lived context inside a `using` block
        /// while GetJobDetails uses the injected one. Taking the context keeps
        /// this helper correct for both without duplicating the query.
        ///
        /// Returns null for a single-day job (no series), so the frontend can
        /// distinguish "not a series" from "series with nothing earned yet".
        /// </summary>
        private static decimal? GetSeriesEarnedSoFar(
            BabySitterBooking_and_BabyMinderEntities ctx, int? seriesId)
        {
            if (!seriesId.HasValue) return null;

            // SUM over zero rows is NULL, so a brand-new series reports 0
            // rather than disappearing.
            return ctx.Database
                .SqlQuery<decimal?>(
                    "SELECT SUM(Payment) FROM Job " +
                    "WHERE JobSeries_ID = @p0 AND IsDeleted = 0 " +
                    "  AND Status = 'Completed'",
                    seriesId.Value)
                .FirstOrDefault() ?? 0m;
        }

        /// <summary>
        /// Phase 10.0 / 2A — persists the parent's serialized task allocation onto a job row.
        /// AssignedTasks lives on Job but outside the frozen EDMX, so it is
        /// written via raw SQL (same audited pattern as Latitude/Longitude).
        /// NULL represents zero tasks or historical bookings.
        /// </summary>
        private void PersistAssignedTasksJson(int jobId, string tasksJson)
        {
            object storedValue = !string.IsNullOrWhiteSpace(tasksJson)
                ? (object)tasksJson
                : DBNull.Value;

            _db.Database.ExecuteSqlCommand(
                "UPDATE Job SET AssignedTasks = @p0 WHERE Job_ID = @p1",
                storedValue, jobId);
        }

        // ========================================================================
        // Phase 2B — Active-job task management (parent adds/removes tasks per child)
        // ========================================================================

        public JobDetailsResultDto GetJobTasks(int jobId, int parentId)
        {
            if (jobId <= 0) throw new ArgumentException("Job ID must be a positive integer.");
            if (parentId <= 0) throw new ArgumentException("Parent ID must be a positive integer.");

            ExpireStaleJobs();

            var j = _db.Jobs.FirstOrDefault(x => x.Job_ID == jobId && !x.IsDeleted);
            if (j == null) return null;

            if (!GuardianAccessHelper.ParentCanAccessJob(_db, parentId, j))
                throw new UnauthorizedAccessException("Access denied: you do not own this job.");

            return GetJobDetails(jobId);
        }

        public JobDetailsResultDto UpdateChildTasks(int jobId, int parentId, int childId, IEnumerable<string> requestedTasks)
        {
            if (jobId <= 0) throw new ArgumentException("Job ID must be a positive integer.");
            if (parentId <= 0) throw new ArgumentException("Parent ID must be a positive integer.");
            if (childId <= 0) throw new ArgumentException("Child ID must be a positive integer.");

            ExpireStaleJobs();

            var j = _db.Jobs.FirstOrDefault(x => x.Job_ID == jobId && !x.IsDeleted);
            if (j == null) throw new KeyNotFoundException("Job not found.");

            if (!GuardianAccessHelper.ParentCanAccessJob(_db, parentId, j))
                throw new UnauthorizedAccessException("Access denied: you do not own this job.");

            string status = j.Status ?? string.Empty;
            if (!string.Equals(status, "In Progress", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Tasks can only be modified while the session is In Progress.");

            var jobChildren = GetJobChildren(jobId);
            if (!jobChildren.Any(c => c.Child_ID == childId))
                throw new ArgumentException($"Child ID {childId} does not belong to this booking.");

            var normalizedTasks = AssignedTaskCatalog.Normalize(requestedTasks);

            var assignedTasksRaw = _db.Database.SqlQuery<string>(
                "SELECT AssignedTasks FROM Job WHERE Job_ID = @p0", jobId).FirstOrDefault();
            var taskResult = AssignedTaskCatalog.DeserializeSmart(assignedTasksRaw);

            var validChildIds = new HashSet<int>(jobChildren.Select(c => c.Child_ID));

            List<ChildTaskAssignmentDto> childTasks;

            if (taskResult.TaskAllocationVersion == 2 && taskResult.ChildTasks != null)
            {
                childTasks = taskResult.ChildTasks
                    .Select(ct => new ChildTaskAssignmentDto
                    {
                        ChildId = ct.ChildId,
                        Tasks = ct.Tasks != null ? new List<string>(ct.Tasks) : new List<string>()
                    })
                    .ToList();

                var existing = childTasks.FirstOrDefault(ct => ct.ChildId == childId);
                if (existing != null)
                {
                    existing.Tasks = normalizedTasks;
                }
                else
                {
                    childTasks.Add(new ChildTaskAssignmentDto
                    {
                        ChildId = childId,
                        Tasks = normalizedTasks
                    });
                }

                foreach (var cid in validChildIds)
                {
                    if (!childTasks.Any(ct => ct.ChildId == cid))
                    {
                        childTasks.Add(new ChildTaskAssignmentDto
                        {
                            ChildId = cid,
                            Tasks = new List<string>()
                        });
                    }
                }
            }
            else if (taskResult.TaskAllocationVersion == 1 && taskResult.AllTasksFlat != null)
            {
                childTasks = validChildIds
                    .Select(cid => new ChildTaskAssignmentDto
                    {
                        ChildId = cid,
                        Tasks = new List<string>()
                    })
                    .ToList();

                foreach (var ct in childTasks)
                {
                    ct.Tasks = new List<string>(taskResult.AllTasksFlat);
                }

                var target = childTasks.FirstOrDefault(ct => ct.ChildId == childId);
                if (target != null)
                {
                    target.Tasks = normalizedTasks;
                }
            }
            else
            {
                childTasks = validChildIds
                    .Select(cid => new ChildTaskAssignmentDto
                    {
                        ChildId = cid,
                        Tasks = new List<string>()
                    })
                    .ToList();

                var target = childTasks.FirstOrDefault(ct => ct.ChildId == childId);
                if (target != null)
                {
                    target.Tasks = normalizedTasks;
                }
            }

            string tasksJson = AssignedTaskCatalog.Serialize(childTasks);

            object storedValue = !string.IsNullOrWhiteSpace(tasksJson)
                ? (object)tasksJson
                : DBNull.Value;

            _db.Database.ExecuteSqlCommand(
                "UPDATE Job SET AssignedTasks = @p0 WHERE Job_ID = @p1",
                storedValue, jobId);

            return GetJobDetails(jobId);
        }

        public JobDetailsResultDto RemoveChildTasks(int jobId, int parentId, int childId)
        {
            return UpdateChildTasks(jobId, parentId, childId, Enumerable.Empty<string>());
        }

        // =========================================================================
        // Phase 1A helpers - recurring series validation / counting / config
        // =========================================================================

        /// <summary>
        /// Normalizes a weekday token ('Monday', 'mon', 'Thu', ...) to a
        /// DayOfWeek using the same English-name semantics as Phase 1A series expansion
        /// (full name OR 3-letter, case-insensitive).
        /// </summary>
        internal static bool TryNormalizeWeekday(string raw, out DayOfWeek day)
        {
            day = DayOfWeek.Sunday;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var t = raw.Trim();
            if (Enum.GetNames(typeof(DayOfWeek)).Any(n => n.Equals(t, StringComparison.OrdinalIgnoreCase)))
            {
                day = (DayOfWeek)Enum.Parse(typeof(DayOfWeek), t, true);
                return true;
            }
            var three = t.Length >= 3 ? t.Substring(0, 3).ToLowerInvariant() : t.ToLowerInvariant();
            switch (three)
            {
                case "mon": day = DayOfWeek.Monday; return true;
                case "tue": day = DayOfWeek.Tuesday; return true;
                case "wed": day = DayOfWeek.Wednesday; return true;
                case "thu": day = DayOfWeek.Thursday; return true;
                case "fri": day = DayOfWeek.Friday; return true;
                case "sat": day = DayOfWeek.Saturday; return true;
                case "sun": day = DayOfWeek.Sunday; return true;
                default: return false;
            }
        }

        /// <summary>
        /// Arithmetic occurrence count over the INCLUSIVE [start, end] range.
        /// Bounded work regardless of span (full weeks * mask size + at most 7
        /// remainder checks). Used BEFORE any write (E5/E6 ceiling enforcement).
        /// </summary>
        public static int CountSeriesOccurrences(DateTime start, DateTime end, ICollection<DayOfWeek> wanted)
        {
            if (end < start || wanted == null || wanted.Count == 0) return 0;
            int span = (int)(end - start).TotalDays;      // inclusive => span+1 calendar dates
            int fullWeeks = span / 7;
            int rem = span % 7;
            int count = fullWeeks * wanted.Count;         // each complete week contributes every mask day once
            for (int o = 0; o <= rem; o++)                // remainder offsets after the last full week
            {
                var d = (DayOfWeek)(((int)start.DayOfWeek + o) % 7);
                if (wanted.Contains(d)) count++;
            }
            return count;
        }

        /// <summary>Day-by-day reference counter (mirrors Phase 1A series expansion exactly).
        /// Parity-tested against CountSeriesOccurrences for every regression span.</summary>
        public static int CountSeriesOccurrencesByIteration(DateTime start, DateTime end, ICollection<DayOfWeek> wanted)
        {
            if (end < start || wanted == null || wanted.Count == 0) return 0;
            int c = 0;
            for (var d = start; d <= end; d = d.AddDays(1))
                if (wanted.Contains(d.DayOfWeek)) c++;
            return c;
        }

        /// <summary>Builds the SQL-side mask csv (',Mon,Wed,') for language-independent weekday matching.</summary>
        private static string BuildWeekdayMaskCsv(IEnumerable<DayOfWeek> wanted)
        {
            return "," + string.Join(",", wanted.OrderBy(d => d).Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d))) + ",";
        }

        private static int ReadMaxSeriesOccurrences()
        {
            var raw = ConfigurationManager.AppSettings["MaxSeriesOccurrences"];
            int v;
            return int.TryParse(raw, out v) && v > 0 ? v : 6000;
        }

        public CreateJobResult CreateJobForSitter(CreateJobDto dto)
        {
            if (dto == null)
                throw new ArgumentNullException(nameof(dto));

            if (dto.ParentId <= 0 || dto.SitterId <= 0)
                throw new ArgumentException("Parent ID and Sitter ID must be positive integers.");

            // When NOT booking for all children, ChildId must be positive
            if (!dto.IsForAllChildren && dto.ChildId <= 0)
                throw new ArgumentException("Child ID must be a positive integer.");

            var lockoutRow = _db.Database
                .SqlQuery<SitterLockoutRow>(
                    "SELECT Sitter_ID, SitterLockedUntil FROM Babysitter WHERE Sitter_ID = @p0",
                    dto.SitterId)
                .FirstOrDefault();

            if (lockoutRow != null
                && lockoutRow.SitterLockedUntil.HasValue
                && lockoutRow.SitterLockedUntil.Value > DateTime.UtcNow)
            {
                throw new InvalidOperationException(
                    "This sitter is temporarily unavailable and will resume bookings after " +
                    lockoutRow.SitterLockedUntil.Value.ToString("HH:mm") + " UTC. " +
                    "Please choose another sitter.");
            }

            // 1. Get sitter's hourly rate (must be active & not paused)
            var sitter = _db.Babysitters.FirstOrDefault(s => s.Sitter_ID == dto.SitterId && !s.IsDeleted);
            if (sitter == null)
                throw new InvalidOperationException("Sitter not found or inactive.");
            if (SitterEligibilityHelper.IsSitterPaused(sitter.AvailabilityStatus))
                throw new InvalidOperationException("This babysitter has paused their availability and is not accepting new bookings.");
            if (ParentSitterPreferenceHelper.IsSitterBlockedByParent(_db, dto.ParentId, dto.SitterId))
                throw new InvalidOperationException("You have blocked this babysitter and cannot create a booking with them.");

            // Workstream A: Backend eligibility re-validation before creating booking
            if (dto.MinAge.HasValue || dto.MaxAge.HasValue || !string.IsNullOrWhiteSpace(dto.PreferredGender))
            {
                string sitterGender = SitterEligibilityHelper.GetSitterGender(_db, sitter.Sitter_ID);
                if (!SitterEligibilityHelper.MatchesEligibility(
                    sitter.DOB, sitterGender, dto.MinAge, dto.MaxAge, dto.PreferredGender, out string eligReason))
                {
                    throw new InvalidOperationException(eligReason);
                }
            }

            // 2. Determine which children to book for (primary parent OR linked ChildGuardian)
            var accessibleChildIds = GuardianAccessHelper.GetBookingAuthorizedChildIds(_db, dto.ParentId);
            List<int> childIdsToBook;
            if (dto.IsForAllChildren && dto.AllChildIds != null && dto.AllChildIds.Count > 0)
            {
                var distinctReqIds = dto.AllChildIds.Where(id => id > 0).Distinct().ToList();
                var validChildren = _db.Children
                    .Where(c => distinctReqIds.Contains(c.Child_ID) && !c.IsDeleted)
                    .Select(c => c.Child_ID)
                    .ToList()
                    .Where(id => accessibleChildIds.Contains(id))
                    .ToList();
                if (validChildren.Count == 0 || validChildren.Count != distinctReqIds.Count)
                    throw new InvalidOperationException("One or more selected children were not found or are not accessible to this parent.");
                childIdsToBook = validChildren;
            }
            else
            {
                var child = _db.Children.FirstOrDefault(c => c.Child_ID == dto.ChildId && !c.IsDeleted);
                if (child == null || !accessibleChildIds.Contains(child.Child_ID))
                    throw new InvalidOperationException("Child not found or inactive.");
                childIdsToBook = new List<int> { dto.ChildId };
            }

            // Phase 5A (B1-B7): Validate each child's age (as of requested service date) and gender
            // against the babysitter's configured child preferences before any DB mutation.
            if (dto.SelectedOccurrences != null && dto.SelectedOccurrences.Count > 0)
            {
                foreach (var occ in dto.SelectedOccurrences)
                {
                    if (occ != null && occ.Date != default(DateTime))
                        ChildEligibilityHelper.ValidateChildrenForSitter(_db, dto.SitterId, childIdsToBook, occ.Date.Date);
                }
            }
            else
            {
                DateTime serviceDateForElig = dto.StartDate != default(DateTime) ? dto.StartDate.Date : DateTime.Today;
                ChildEligibilityHelper.ValidateChildrenForSitter(_db, dto.SitterId, childIdsToBook, serviceDateForElig);
            }

            // Phase 2A — Pre-mutation validation of task allocations against the
            // resolved booking children. Runs before any DB write or transaction.
            string tasksJson;
            if (dto.ChildTasks != null)
            {
                var normalizedChildTasks = AssignedTaskCatalog.NormalizeChildTasks(dto.ChildTasks, childIdsToBook);
                tasksJson = AssignedTaskCatalog.Serialize(normalizedChildTasks);
            }
            else if (dto.AssignedTasks != null)
            {
                tasksJson = AssignedTaskCatalog.SerializeLegacy(dto.AssignedTasks);
            }
            else
            {
                tasksJson = null;
            }

            decimal hourlyRate = ResolveRateForDate(sitter, dto.StartDate);

            var primaryChildId = childIdsToBook[0];
            var primaryChild = _db.Children.FirstOrDefault(c => c.Child_ID == primaryChildId);
            var primaryChildName = primaryChild?.ChildName ?? "Child";
            var parentRow = _db.Parents.FirstOrDefault(p => p.Parent_ID == dto.ParentId);
            string parentName = parentRow != null ? parentRow.FullName : "A parent";

            // 3. Calculate total hours based on start & end time (or SelectedOccurrences)
            var allSlots = _db.TimeSlots.Where(ts => !ts.IsDeleted && ts.StartTime.HasValue && ts.EndTime.HasValue).ToList();

            if (dto.SelectedOccurrences != null && dto.SelectedOccurrences.Count > 0)
            {
                return CreateJobsForSelectedOccurrences(dto, sitter, childIdsToBook, tasksJson, allSlots, primaryChildId, primaryChildName, parentName);
            }

            TimeSpan startTime, endTime;
            if (!TimeSpan.TryParse(dto.StartTime, out startTime) || !TimeSpan.TryParse(dto.EndTime, out endTime))
                throw new ArgumentException("Invalid time format.");

            if (endTime <= startTime)
                throw new ArgumentException("End time must be after start time.");

            // 4. Pre-mutation validation ordering (API-B pattern):
            // Determine and validate which slot IDs cover the requested time range BEFORE creating the job
            List<TimeSlot> selectedSlotObjects;
            if (dto.SlotIds != null && dto.SlotIds.Count > 0)
            {
                var slotIdSet = new HashSet<int>(dto.SlotIds);
                selectedSlotObjects = allSlots.Where(ts => slotIdSet.Contains(ts.Slot_ID)).ToList();
            }
            else
            {
                selectedSlotObjects = allSlots
                    .Where(ts => ts.StartTime.Value < endTime && ts.EndTime.Value > startTime)
                    .ToList();
            }
            var requiredSlotIds = selectedSlotObjects.Select(ts => ts.Slot_ID).ToList();

            if (!requiredSlotIds.Any())
                throw new InvalidOperationException("No suitable time slots found for the given time range.");

            double totalHours = selectedSlotObjects.Sum(ts => (ts.EndTime.Value - ts.StartTime.Value).TotalHours);
            if (totalHours <= 0)
                totalHours = (endTime - startTime).TotalHours;
            decimal payment = hourlyRate * (decimal)totalHours;

            // 5. Determine whether this is a recurring series
            bool isSeries =
                string.Equals(dto.AvailabilityType, "Repeat Days",
                              StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(dto.EndDate)
                && dto.SelectedDays != null
                && dto.SelectedDays.Count > 0;

            // Phase 1A (E1): a recurring request missing EndDate or weekdays must
            // fail loudly instead of silently downgrading to a single-day booking.
            if (string.Equals(dto.AvailabilityType, "Repeat Days", StringComparison.OrdinalIgnoreCase)
                && !isSeries)
            {
                throw new ArgumentException(
                    string.IsNullOrWhiteSpace(dto.EndDate)
                        ? "End date is required for recurring bookings. Choose the last day of the series."
                        : "Select at least one weekday for a recurring booking.");
            }

            if (!isSeries)
            {
                var jobTitle = childIdsToBook.Count == 1
                    ? $"Care needed for {primaryChildName} in {dto.City ?? "your city"} on {dto.StartDate:MMM dd}"
                    : $"Care needed for {childIdsToBook.Count} children in {dto.City ?? "your city"} on {dto.StartDate:MMM dd}";

                int jobId = 0;
                using (var tx = _db.Database.BeginTransaction())
                {
                    int lockResult = AcquireSitterBookingLock(sitter.Sitter_ID);
                    if (lockResult < 0)
                    {
                        throw new InvalidOperationException("Unable to acquire booking lock due to concurrent activity. Please try again.");
                    }

                    ValidateSingleDayAvailability(dto, sitter, dto.StartDate.Date, startTime, endTime, requiredSlotIds);

                    var job = new Job
                    {
                        Parent_ID = dto.ParentId,
                        Child_ID = primaryChildId,          // primary child (backward compatibility)
                        Title = jobTitle,
                        Description = childIdsToBook.Count > 1
                            ? $"Babysitting required for {childIdsToBook.Count} children"
                            : "Babysitting required",
                        JobDate = dto.StartDate.Date,
                        Status = JobStatus.Open.ToDisplayString(),
                        AssignedSitter_ID = null,
                        Payment = payment,
                        City = dto.City ?? "",
                        JobSeries_ID = null,
                        SeriesOccurrenceIndex = 1
                    };

                    _db.Jobs.Add(job);
                    _db.SaveChanges();
                    jobId = job.Job_ID;

                    // 5b. Link every child to this single job (JobChildren lives outside
                    //     the EDMX, so insert via raw SQL — same pattern as JobInvitation).
                    foreach (var childId in childIdsToBook.Distinct())
                    {
                        _db.Database.ExecuteSqlCommand(
                            "INSERT INTO JobChildren (Job_ID, Child_ID, IsDeleted) VALUES (@p0, @p1, 0)",
                            job.Job_ID, childId);
                    }

                    // 6. Create JobTimeSlot entries
                    foreach (var slotId in requiredSlotIds)
                    {
                        _db.JobTimeSlots.Add(new JobTimeSlot
                        {
                            Job_ID = job.Job_ID,
                            Slot_ID = slotId
                        });
                    }

                    _db.SaveChanges();

                    // Auto-invite sitter INSIDE transaction (atomic)
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO JobInvitation (Job_ID, Sitter_ID, Status, InvitedAt) VALUES (@p0, @p1, N'Invited', SYSUTCDATETIME())",
                        job.Job_ID, dto.SitterId);

                    InsertNotification(dto.SitterId, "Sitter",
                        parentName + " invited you to a job: " + jobTitle, "InvitationReceived");

                    // 7. Geo-matching: persist job coordinates via raw SQL
                    if (dto.Latitude.HasValue && dto.Longitude.HasValue)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE Job SET Latitude = @p0, Longitude = @p1 WHERE Job_ID = @p2",
                            dto.Latitude.Value, dto.Longitude.Value, job.Job_ID);
                    }

                    // Phase 10.0 / 2A — carry the booking's task allocation onto the job.
                    PersistAssignedTasksJson(job.Job_ID, tasksJson);

                    tx.Commit();
                }

                var message = childIdsToBook.Count > 1
                    ? $"Booking request sent for {childIdsToBook.Count} children. The sitter can now accept it."
                    : "Job created successfully. The sitter can now accept it.";

                return new CreateJobResult
                {
                    Success = true,
                    Message = message,
                    JobId = jobId,
                    JobSeries_ID = null,
                    SeriesCount = 1
                };
            }

            // ========================================================================
            // Series creation path - Phase 1A: one atomic transaction, set-based
            // writes, requested EndDate honored EXACTLY or rejected before any write.
            // ========================================================================
            DateTime seriesStart = dto.StartDate.Date;

            // E1/E3/E4 - EndDate required, parseable 'yyyy-MM-dd', within SQL date bounds
            if (string.IsNullOrWhiteSpace(dto.EndDate))
                throw new ArgumentException("End date is required for recurring bookings. Choose the last day of the series.");
            DateTime seriesEnd;
            if (!DateTime.TryParseExact(dto.EndDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                        DateTimeStyles.None, out seriesEnd))
                throw new ArgumentException("End date is not a valid date (expected YYYY-MM-DD).");
            seriesEnd = seriesEnd.Date;
            if (seriesEnd < new DateTime(1900, 1, 1) || seriesEnd > new DateTime(9999, 12, 31))
                throw new ArgumentException("End date must be between 1900-01-01 and 9999-12-31.");

            // E2 - ordering
            if (seriesEnd < seriesStart)
                throw new ArgumentException("End date must be on or after start date.");

            // E7 - 1,825-day maximum span (5 years). Backend is authoritative.
            // spanDays = (seriesEnd - seriesStart).TotalDays; inclusive calendar dates = spanDays + 1.
            int spanDays = (int)(seriesEnd - seriesStart).TotalDays;
            if (spanDays >= 1825)
                throw new InvalidOperationException(
                    $"Series span cannot exceed 1,825 calendar days (5 years). Requested span is {spanDays} days. " +
                    "Shorten the end date or book a single day instead.");

            // Weekday mask - same semantics as before (full or 3-letter, English, case-insensitive)
            var wantedDays = new HashSet<DayOfWeek>();
            foreach (var rawDay in dto.SelectedDays)
            {
                DayOfWeek dow;
                if (!TryNormalizeWeekday(rawDay, out dow))
                    throw new ArgumentException($"Invalid weekday: '{rawDay}'. Expected Monday, Mon, etc.");
                wantedDays.Add(dow);
            }
            if (wantedDays.Count == 0)
                throw new ArgumentException("Select at least one weekday.");

            // E6/E5 - occurrence count computed BEFORE any write
            int occCount = CountSeriesOccurrences(seriesStart, seriesEnd, wantedDays);
            if (occCount == 0)
                throw new InvalidOperationException("No dates matched the selected weekdays in that range.");
            int ceiling = ReadMaxSeriesOccurrences();
            if (occCount > ceiling)
                throw new InvalidOperationException(
                    $"This schedule would create {occCount} bookings (limit {ceiling}). " +
                    "Reduce the number of weekdays per week or shorten the end date.");

            // Phase 5A remediation: validate child eligibility across EVERY generated occurrence date
            // in the recurring series before any DB write.
            for (var occDate = seriesStart; occDate <= seriesEnd; occDate = occDate.AddDays(1))
            {
                if (wantedDays.Contains(occDate.DayOfWeek))
                    ChildEligibilityHelper.ValidateChildrenForSitter(_db, dto.SitterId, childIdsToBook, occDate);
            }

            // No contract span limit: the mandatory end date is the business boundary.
            // Occurrence count is capped by MaxSeriesOccurrences (checked above); no
            // date within [seriesStart, seriesEnd] is ever silently dropped.

            // G1: recurring ("Repeat Days") creation requires the dbo.JobSeries
            // schema. This is a read-only pre-write availability check - it never
            // writes, and it must run before any JobSeries lookup so that a missing
            // schema cannot surface to the client as a raw SQL error. A missing
            // table means recurring bookings are unavailable; the client should
            // switch to a single-day booking.
            if (dto.AvailabilityType.Equals("Repeat Days", StringComparison.OrdinalIgnoreCase)
                && !JobSeriesTableExists())
            {
                return new CreateJobResult
                {
                    Success = false,
                    Message = "Recurring bookings are temporarily unavailable. Please book a single day instead.",
                    PreferSingleDay = true
                };
            }

            // Idempotency fast path - replays a COMMITTED duplicate with no writes.
            if (!string.IsNullOrWhiteSpace(dto.ClientRequestId))
            {
                var pre = _seriesRepo.FindByClientRequestId(dto.ClientRequestId);
                if (pre != null)
                {
                    if (pre.ParentId != dto.ParentId)
                        throw new InvalidOperationException("Request id conflict. Retry with a new request id.");
                    return new CreateJobResult
                    {
                        Success = true,
                        Message = $"Duplicate request; returning original series ({pre.OccurrenceCount} bookings).",
                        JobId = pre.HeadJobId,
                        JobSeries_ID = pre.JobSeries_ID,
                        SeriesCount = pre.OccurrenceCount,
                        IdempotentReplay = true
                    };
                }
            }

            // Setup shared by the transactional writes below
            var wantedList = wantedDays.OrderBy(d => d).ToList();
            string maskCsv = BuildWeekdayMaskCsv(wantedList);
            string maskDisplay = string.Join(",", wantedList.Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d)));
            DateTime headDate = seriesStart;
            while (headDate <= seriesEnd && !wantedDays.Contains(headDate.DayOfWeek))
                headDate = headDate.AddDays(1);
            if (headDate > seriesEnd)
                throw new InvalidOperationException("No dates matched the selected weekdays in that range.");
            string titleBase = childIdsToBook.Count == 1
                ? $"Care needed for {primaryChildName} in {dto.City ?? "your city"}"
                : $"Care needed for {childIdsToBook.Count} children in {dto.City ?? "your city"}";
            string titleSuffix = $" of {occCount})";
            string jobDescription = childIdsToBook.Count > 1
                ? $"Babysitting required for {childIdsToBook.Count} children"
                : "Babysitting required";
            int headJobId = 0;

            try
            {
                using (var tx = _db.Database.BeginTransaction())
                {
                    // D1 - Booking-time availability revalidation (requirement D)
                    // Reuses the same availability eligibility policy as MatchingService.SearchSitters.
                    // Runs inside the transaction AFTER acquiring an exclusive sitter booking lock
                    // so two concurrent requests cannot both validate and book overlapping schedules.
                    // The lock is transaction-owned: released automatically on commit or rollback.
                    int lockResult = AcquireSitterBookingLock(sitter.Sitter_ID);
                    if (lockResult < 0)
                    {
                        throw new InvalidOperationException("Unable to acquire booking lock due to concurrent activity. Please try again.");
                    }

                    if (isSeries)
                    {
                        ValidateSeriesAvailability(dto, sitter, seriesStart, seriesEnd, wantedDays, startTime, endTime, requiredSlotIds);
                    }
                    else
                    {
                        ValidateSingleDayAvailability(dto, sitter, seriesStart, startTime, endTime, requiredSlotIds);
                    }

                    // 1) head job - identity read in the SAME batch (no cross-batch SCOPE_IDENTITY)
                    headJobId = _db.Database.SqlQuery<int>(
                        "INSERT INTO Job (Parent_ID, Child_ID, Title, Description, JobDate, Status, Payment, City, IsDeleted, JobSeries_ID, SeriesOccurrenceIndex) " +
                        "VALUES (@p0, @p1, @p2, @p3, @p4, N'Open', @p5, @p6, 0, NULL, 1); SELECT CAST(SCOPE_IDENTITY() AS int);",
                        new SqlParameter("@p0", SqlDbType.Int) { Value = dto.ParentId },
                        new SqlParameter("@p1", SqlDbType.Int) { Value = primaryChildId },
                        new SqlParameter("@p2", SqlDbType.NVarChar, 200) { Value = titleBase + " (Series 1" + titleSuffix },
                        new SqlParameter("@p3", SqlDbType.NVarChar) { Value = jobDescription },
                        new SqlParameter("@p4", SqlDbType.Date) { Value = headDate },
                        new SqlParameter("@p5", SqlDbType.Decimal) { Value = payment },
                        new SqlParameter("@p6", SqlDbType.NVarChar, 100) { Value = dto.City ?? "" })
                        .First();

                    // 2) series rule row - requested StartDate/EndDate stored VERBATIM. This
                    //    insert is also the idempotency gate (unique ClientRequestId key).
                    _seriesRepo.Insert(headJobId, seriesStart, seriesEnd, maskDisplay,
                        startTime, endTime, "Active", dto.ClientRequestId);

                    // 3) head self-reference + assigned-task JSON
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE Job SET JobSeries_ID = @p0, AssignedTasks = @p1 WHERE Job_ID = @p2",
                        headJobId, (object)tasksJson ?? DBNull.Value, headJobId);

                    // 4) sibling occurrences - ONE set-based INSERT. Every date in the
                    //    validated [seriesStart, seriesEnd] range is generated by a recursive
                    //    CTE (OPTION MAXRECURSION 0) so no occurrence can be silently dropped
                    //    due to a sys.all_objects row-count limit; only dates after the head
                    //    occurrence that match the weekday mask are inserted.
                    _db.Database.ExecuteSqlCommand(
                        ";WITH dates AS (" +
                        "  SELECT CAST(@start AS date) AS dt " +
                        "  UNION ALL " +
                        "  SELECT DATEADD(DAY, 1, dt) FROM dates WHERE dt < @end" +
                        "), d AS (" +
                        "  SELECT dt FROM dates WHERE dt > @headDate AND dt <= @end " +
                        "    AND CHARINDEX(',' + CASE ((DATEDIFF(DAY, '20000103', dt) % 7) + 7) % 7 WHEN 0 THEN 'Mon' WHEN 1 THEN 'Tue' WHEN 2 THEN 'Wed' WHEN 3 THEN 'Thu' WHEN 4 THEN 'Fri' WHEN 5 THEN 'Sat' WHEN 6 THEN 'Sun' END + ',', @mask) > 0" +
                        ")" +
                        "INSERT INTO Job (Parent_ID, Child_ID, Title, Description, JobDate, Status, Payment, City, IsDeleted, JobSeries_ID, SeriesOccurrenceIndex, AssignedTasks) " +
                        "SELECT @pid, @cid, @tprefix + CAST(ROW_NUMBER() OVER (ORDER BY d.dt) + 1 AS varchar(12)) + @tsuffix, @desc, d.dt, N'Open', @pay, @city, 0, @head, ROW_NUMBER() OVER (ORDER BY d.dt) + 1, @tasks " +
                        "FROM d " +
                        "OPTION (MAXRECURSION 0)",
                        new SqlParameter("@start", SqlDbType.Date) { Value = seriesStart },
                        new SqlParameter("@end", SqlDbType.Date) { Value = seriesEnd },
                        new SqlParameter("@pid", SqlDbType.Int) { Value = dto.ParentId },
                        new SqlParameter("@cid", SqlDbType.Int) { Value = primaryChildId },
                        new SqlParameter("@tprefix", SqlDbType.NVarChar) { Value = titleBase + " (Series " },
                        new SqlParameter("@tsuffix", SqlDbType.NVarChar) { Value = titleSuffix },
                        new SqlParameter("@desc", SqlDbType.NVarChar) { Value = jobDescription },
                        new SqlParameter("@pay", SqlDbType.Decimal) { Value = payment },
                        new SqlParameter("@city", SqlDbType.NVarChar, 100) { Value = dto.City ?? "" },
                        new SqlParameter("@head", SqlDbType.Int) { Value = headJobId },
                        new SqlParameter("@headDate", SqlDbType.Date) { Value = headDate },
                        new SqlParameter("@tasks", SqlDbType.NVarChar) { Value = (object)tasksJson ?? DBNull.Value },
                        new SqlParameter("@mask", SqlDbType.NVarChar, 64) { Value = maskCsv });

                    // Every occurrence participates in later geo-aware matching,
                    // so apply the selected location only after siblings exist.
                    if (dto.Latitude.HasValue && dto.Longitude.HasValue)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE Job SET Latitude = @p0, Longitude = @p1 WHERE JobSeries_ID = @p2",
                            dto.Latitude.Value, dto.Longitude.Value, headJobId);
                    }

                    // 5) children (set-based across the whole series)
                    foreach (var childId in childIdsToBook.Distinct())
                    {
                        _db.Database.ExecuteSqlCommand(
                            "INSERT INTO JobChildren (Job_ID, Child_ID, IsDeleted) SELECT Job_ID, @p0, 0 FROM Job WHERE JobSeries_ID = @p1",
                            childId, headJobId);
                    }

                    // 6) time slots (set-based across the whole series)
                    foreach (var slotId in requiredSlotIds)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "INSERT INTO JobTimeSlot (Job_ID, Slot_ID) SELECT Job_ID, @p0 FROM Job WHERE JobSeries_ID = @p1",
                            slotId, headJobId);
                    }

                    // 7) auto-invite INSIDE the transaction - a failed invite rolls back
                    //    the whole series instead of leaving a partially-created booking.
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO JobInvitation (Job_ID, Sitter_ID, Status, InvitedAt) " +
                        "SELECT j.Job_ID, @sitter, N'Invited', SYSUTCDATETIME() FROM Job j " +
                        "WHERE j.JobSeries_ID = @head AND NOT EXISTS " +
                        "(SELECT 1 FROM JobInvitation i WHERE i.Job_ID = j.Job_ID AND i.Sitter_ID = @sitter)",
                        new SqlParameter("@sitter", SqlDbType.Int) { Value = dto.SitterId },
                        new SqlParameter("@head", SqlDbType.Int) { Value = headJobId });

                    // 8) ONE notification on the SAME context/transaction. Deliberately NOT
                    //    NotificationService - it owns a separate per-call context, which
                    //    would break transactional atomicity.
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO Notification (UserID, UserRole, Message, IsRead, CreatedAt, Type, IsDeleted) " +
                        "VALUES (@p0, N'Sitter', @p1, 0, GETDATE(), N'InvitationReceived', 0)",
                        dto.SitterId,
                        parentName + " invited you to a job: " + titleBase + " (Series 1" + titleSuffix);

                    tx.Commit();
                }
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                // Uniqueness conflict (idempotency key or series-date safeguard). The
                // using-block has ALREADY rolled back and disposed the transaction
                // before this catch runs, and the replay lookup below uses a FRESH
                // context so it can never observe the dead transaction's state.
                if (string.IsNullOrWhiteSpace(dto.ClientRequestId)) throw;
                using (var fresh = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var existing = new JobSeriesRepository(fresh).FindByClientRequestId(dto.ClientRequestId);
                    if (existing == null || existing.ParentId != dto.ParentId)
                        throw new InvalidOperationException("Request id conflict. Retry with a new request id.");
                    return new CreateJobResult
                    {
                        Success = true,
                        Message = $"Duplicate request; returning original series ({existing.OccurrenceCount} bookings).",
                        JobId = existing.HeadJobId,
                        JobSeries_ID = existing.JobSeries_ID,
                        SeriesCount = existing.OccurrenceCount,
                        IdempotentReplay = true
                    };
                }
            }

            return new CreateJobResult
            {
                Success = true,
                Message = $"Series created: {occCount} bookings.",
                JobId = headJobId,
                JobSeries_ID = headJobId,
                SeriesCount = occCount
            };
        }

        // Lazy expiration: any job still Open/Assigned whose booking window
        // (JobDate + last slot EndTime) has fully passed is auto-cancelled with
        // an audit trail. Runs on read so stale bookings never linger in
        // Upcoming/Open lists. Uses raw SQL (same pattern as the CancellationReason
        // UPDATE used by the session lockout logic below).
        private void ExpireStaleJobs(int? parentId = null, int? sitterId = null)
        {
            var sql = @"
                UPDATE j
                SET j.Status = 'Cancelled',
                    j.CancellationReason = 'Booking window expired without session start',
                    j.CancelledAt = GETUTCDATE()
                FROM Job j
                WHERE j.IsDeleted = 0
                  AND j.Status IN ('Open','Assigned')
                  AND j.JobDate IS NOT NULL
                  AND (@p0 IS NULL OR j.Parent_ID = @p0)
                  AND (@p1 IS NULL OR j.AssignedSitter_ID = @p1)
                  AND DATEADD(
                          MINUTE,
                          DATEDIFF(MINUTE, 0, CAST((
                              SELECT MAX(ts.EndTime)
                              FROM JobTimeSlot jts2
                              INNER JOIN TimeSlot ts ON ts.Slot_ID = jts2.Slot_ID
                              WHERE jts2.Job_ID = j.Job_ID
                          ) AS DATETIME)),
                          CAST(j.JobDate AS DATETIME)
                      ) < GETDATE()";

            _db.Database.ExecuteSqlCommand(sql, parentId, sitterId);
        }

        public ParentJobItemDto GetJobById(int jobId)
        {
            ExpireStaleJobs();

            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
                if (job == null) return null;

                var slotTimes = db.JobTimeSlots
                    .Where(js => js.Job_ID == job.Job_ID)
                    .Select(js => new ParentJobSlotTimeDto { StartTime = js.TimeSlot.StartTime, EndTime = js.TimeSlot.EndTime })
                    .ToList();

                var dto = new ParentJobItemDto
                {
                    Job_ID = job.Job_ID,
                    Parent_ID = job.Parent_ID,
                    Title = job.Title,
                    JobDate = job.JobDate,
                    Status = job.Status,
                    City = job.City,
                    Payment = job.Payment,
                    AssignedSitter_ID = job.AssignedSitter_ID,
                    ChildName = job.Child?.ChildName ?? "Unknown",
                    SitterName = job.Babysitter?.FullName ?? "Unknown",
                    SitterPhone = job.Babysitter?.PhoneNumber,
                    SitterPicture = job.Babysitter?.PictureAddress,
                    SlotTimes = slotTimes,
                    SessionStartedAt = job.SessionStartedAt,
                    SessionEndedAt = job.SessionEndedAt,
                };

                var series = GetSeriesSummary(job.Job_ID, job.JobSeries_ID);
                dto.JobSeries_ID = series.Id;
                dto.SeriesOccurrenceIndex = series.Index;
                dto.SeriesTotalCount = series.Count;
                dto.SeriesTotalPayment = series.TotalPayment;
                // Phase 8c: "Earned so far" across completed days. Uses this
                // method's own short-lived `db` context.
                dto.SeriesEarnedSoFar = GetSeriesEarnedSoFar(db, job.JobSeries_ID);
                dto.SeriesStartDate = series.StartDate;
                dto.SeriesEndDate = series.EndDate;
                dto.SeriesDays = series.Days;

                // Phase 6 multi-child: the parent-side detail must expose every
                // child booked on this job, not just the primary Job.Child_ID.
                dto.Children = GetJobChildren(jobId);

                // Phase 8J: the Job table stores Latitude/Longitude, but the EDMX
                // model does not map these columns, so read them via raw SQL —
                // the identical pattern already used by GetJobDetails above (and
                // by the geo-matching code in MatchingService). The soft-delete
                // filter mirrors the entity query this method already ran, so a
                // deleted job can never surface coordinates.
                dto.Latitude = db.Database.SqlQuery<double?>(
                    "SELECT Latitude FROM Job WHERE Job_ID = @p0 AND IsDeleted = 0", jobId).FirstOrDefault();
                dto.Longitude = db.Database.SqlQuery<double?>(
                    "SELECT Longitude FROM Job WHERE Job_ID = @p0 AND IsDeleted = 0", jobId).FirstOrDefault();

                return dto;
            }
        }

        public IEnumerable<ParentJobItemDto> GetParentJobs(int parentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be a positive integer.");

            ExpireStaleJobs(parentId: parentId);

            var accessibleJobIds = GuardianAccessHelper.GetAccessibleJobIds(_db, parentId);
            var rawJobs = _db.Jobs
                .Where(j => (j.Parent_ID == parentId || accessibleJobIds.Contains(j.Job_ID)) && !j.IsDeleted)
                .Select(j => new
                {
                    j.Job_ID,
                    j.Parent_ID,
                    j.Title,
                    j.JobDate,
                    j.Status,
                    j.City,
                    j.Payment,
                    j.AssignedSitter_ID,
                    j.SessionStartedAt,
                    j.SessionEndedAt,
                    j.JobSeries_ID,
                    j.SeriesOccurrenceIndex,
                    ChildName = j.Child != null ? (j.Child.IsDeleted ? "Deactivated Child" : j.Child.ChildName) : null,
                    SitterName = j.Babysitter != null ? (j.Babysitter.IsDeleted ? "Deactivated Sitter" : j.Babysitter.FullName) : null,
                    SitterPhone = j.Babysitter != null ? j.Babysitter.PhoneNumber : null,
                    SitterPicture = j.Babysitter != null ? j.Babysitter.PictureAddress : null,
                    SlotTimes = _db.JobTimeSlots
                        .Where(js => js.Job_ID == j.Job_ID)
                        .Select(js => new
                        {
                            StartTime = js.TimeSlot.StartTime,
                            EndTime = js.TimeSlot.EndTime
                        }).ToList()
                })
                .ToList();

            var jobs = rawJobs.Select(j => new ParentJobItemDto
            {
                Job_ID = j.Job_ID,
                Parent_ID = j.Parent_ID,
                Title = j.Title,
                JobDate = j.JobDate,
                Status = j.Status,
                City = j.City,
                Payment = j.Payment,
                AssignedSitter_ID = j.AssignedSitter_ID,
                ChildName = j.ChildName,
                SitterName = j.SitterName,
                SitterPhone = j.SitterPhone,
                SitterPicture = j.SitterPicture,
                SlotTimes = j.SlotTimes.Select(st => new ParentJobSlotTimeDto
                {
                    StartTime = st.StartTime,
                    EndTime = st.EndTime
                }).ToList(),
                SessionStartedAt = j.SessionStartedAt,
                SessionEndedAt = j.SessionEndedAt,
                JobSeries_ID = j.JobSeries_ID,
                SeriesOccurrenceIndex = j.SeriesOccurrenceIndex
            }).ToList();

            // Phase 6 multi-child: attach the full child list per job.
            // Assigned here (not inside the LINQ projection above) because
            // GetJobChildren issues raw SQL and would cause an N+1 query per
            // job. ParentJobItemDto is a reference type, so mutating the
            // materialised elements is visible to the caller.
            foreach (var dto in jobs)
            {
                dto.Children = GetJobChildren(dto.Job_ID);
                var series = GetSeriesSummary(dto.Job_ID, dto.JobSeries_ID);
                dto.SeriesTotalCount = series.Count;
                dto.SeriesTotalPayment = series.TotalPayment;
            }

            return jobs;
        }

        public IEnumerable<OpenJobListItemDto> GetOpenJobs(string city = null)
        {
            string openStatus = JobStatus.Open.ToDisplayString();
            var query = _db.Jobs.Where(j => !j.IsDeleted && j.AssignedSitter_ID == null && j.Status == openStatus && (j.Parent == null || !j.Parent.IsDeleted));

            if (!string.IsNullOrEmpty(city))
            {
                string cityLower = city.Trim().ToLower();
                query = query.Where(j => j.City.ToLower().Trim() == cityLower);
            }

            var jobList = query.ToList();

            string parentRole = UserRole.Parent.ToDisplayString();
            var result = jobList.Select(j => new OpenJobListItemDto
            {
                Job_ID = j.Job_ID,
                Title = j.Title,
                Status = j.Status,
                JobDate = j.JobDate,
                City = j.City,
                Payment = j.Payment,
                ParentAddress = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.Address : null,
                ParentPic = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.PictureAddress : null,
                ParentName = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.FullName : "Deactivated Parent",
                ParentPhone = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.PhoneNumber : null,
                SlotIds = _db.JobTimeSlots
                    .Where(js => js.Job_ID == j.Job_ID)
                    .Select(js => js.Slot_ID)
                    .ToList(),
                Rating = _db.Reviews
                    .Where(r => !r.IsDeleted && r.ReviewFor_ID == j.Parent_ID && r.ReviewForRole == parentRole)
                    .Average(r => (decimal?)r.Rating) ?? 0
            }).ToList();

            return result;
        }

        public JobDetailsResultDto GetJobDetails(int jobId)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");

            ExpireStaleJobs();

            var j = _db.Jobs.FirstOrDefault(x => x.Job_ID == jobId && !x.IsDeleted);
            if (j == null)
                return null;

            var currentUserId = ClaimsPrincipalHelper.GetUserId();
            var currentRole = ClaimsPrincipalHelper.GetRole();

            bool isParentOwner = (currentRole == UserRole.Parent.ToDisplayString() && GuardianAccessHelper.ParentCanAccessJob(_db, currentUserId, j));
            bool isAssignedSitter = (currentRole == UserRole.Sitter.ToDisplayString() && j.AssignedSitter_ID == currentUserId);

            // An invited sitter (JobInvitation status 'Invited' or 'Accepted') must be able
            // to see the job so they can decide whether to accept. JobInvitation is not a
            // mapped entity, so query it with raw SQL (same pattern as JobInvitationService).
            bool isInvitedSitter = false;
            if (currentRole == UserRole.Sitter.ToDisplayString())
            {
                int inviteCount = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM JobInvitation WHERE Job_ID = @p0 AND Sitter_ID = @p1 AND Status IN ('Invited','Accepted')",
                    jobId, currentUserId).FirstOrDefault();
                isInvitedSitter = inviteCount > 0;
            }

            if (!isParentOwner && !isAssignedSitter && !isInvitedSitter)
            {
                throw new UnauthorizedAccessException("Access denied: you do not have permission to view this job.");
            }

            var slotIds = _db.JobTimeSlots
                .Where(js => js.Job_ID == jobId)
                .Select(js => js.Slot_ID)
                .ToList();
            var slotTimes = _db.JobTimeSlots
                .Where(js => js.Job_ID == jobId)
                .Select(js => new ParentJobSlotTimeDto
                {
                    StartTime = js.TimeSlot.StartTime,
                    EndTime = js.TimeSlot.EndTime
                })
                .ToList();

            string parentRole = UserRole.Parent.ToDisplayString();
            var parentRating = _db.Reviews
                .Where(r => !r.IsDeleted && r.ReviewFor_ID == j.Parent_ID && r.ReviewForRole == parentRole)
                .Average(r => (decimal?)r.Rating) ?? 0;

            int childAge = 0;
            if (j.Child?.DOB != null)
            {
                childAge = DateTime.Now.Year - j.Child.DOB.Year;
                if (DateTime.Now < j.Child.DOB.AddYears(childAge)) childAge--;
            }

            var dto = new JobDetailsResultDto
            {
                Job_ID = j.Job_ID,
                Title = j.Title,
                Description = j.Description,
                JobDate = j.JobDate,
                Status = j.Status,
                City = j.City,
                Payment = j.Payment,
                SlotIds = slotIds,
                SlotTimes = slotTimes,
                ParentName = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.FullName : "Deactivated Parent",
                ParentAddress = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.Address : null,
                ParentPic = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.PictureAddress : null,
                ParentRating = parentRating,
                ChildName = (j.Child != null && !j.Child.IsDeleted) ? j.Child.ChildName : "Unknown Child",
                ChildAge = childAge,
                Gender = (j.Child != null && !j.Child.IsDeleted) ? j.Child.Gender : null,
                PictureAddress = (j.Child != null && !j.Child.IsDeleted) ? j.Child.PictureAddress : null,
                AssignedSitter_ID = j.AssignedSitter_ID,
                Parent_ID = j.Parent_ID,
                SessionStartedAt = j.SessionStartedAt,
                SessionEndedAt = j.SessionEndedAt
            };

            // Phase 6 multi-child: populate the children list
            dto.Children = GetJobChildren(jobId);

            // Get Directions: the Job table stores Latitude/Longitude, but the
            // EDMX model does not map these columns, so read them via raw SQL
            // (same pattern as the geo-matching code in MatchingService).
            dto.Latitude = _db.Database.SqlQuery<double?>(
                "SELECT Latitude FROM Job WHERE Job_ID = @p0", jobId).FirstOrDefault();
            dto.Longitude = _db.Database.SqlQuery<double?>(
                "SELECT Longitude FROM Job WHERE Job_ID = @p0", jobId).FirstOrDefault();

            // Phase 10.0 / 2A — read the task allocation persisted at booking time.
            // The column lives outside the frozen EDMX, so it is read via raw
            // SQL (same pattern as Latitude/Longitude above).
            var assignedTasksRaw = _db.Database.SqlQuery<string>(
                "SELECT AssignedTasks FROM Job WHERE Job_ID = @p0", jobId).FirstOrDefault();
            var taskResult = AssignedTaskCatalog.DeserializeSmart(assignedTasksRaw);
            var validJobChildIds = new HashSet<int>(
                dto.Children != null ? dto.Children.Select(c => c.Child_ID) : Enumerable.Empty<int>());

            if (taskResult.TaskAllocationVersion == 2)
            {
                bool hasOrphanedChild = taskResult.ChildTasks.Any(ct => !validJobChildIds.Contains(ct.ChildId));
                if (hasOrphanedChild)
                {
                    Trace.TraceWarning(
                        $"JobService.GetJobDetails: Stored V2 allocation for Job {jobId} contains child IDs not belonging to this job. Discarding V2 allocation to prevent cross-child leakage.");
                    dto.TaskAllocationVersion = 0;
                    dto.ChildTasks = new List<ChildTaskAssignmentDto>();
                    dto.AssignedTasks = new List<string>();
                }
                else
                {
                    dto.TaskAllocationVersion = 2;
                    dto.ChildTasks = taskResult.ChildTasks;
                    dto.AssignedTasks = taskResult.AllTasksFlat;

                    if (dto.Children != null)
                    {
                        foreach (var child in dto.Children)
                        {
                            var match = taskResult.ChildTasks.FirstOrDefault(ct => ct.ChildId == child.Child_ID);
                            child.AssignedTasks = match != null ? match.Tasks : new List<string>();
                        }
                    }
                }
            }
            else
            {
                dto.TaskAllocationVersion = taskResult.TaskAllocationVersion;
                dto.ChildTasks = taskResult.ChildTasks;
                dto.AssignedTasks = taskResult.AllTasksFlat;
            }

            // Phase 8c: "Earned so far" across completed days of this series.
            // Uses the injected _db (this method has no local context).
            dto.SeriesEarnedSoFar = GetSeriesEarnedSoFar(_db, j.JobSeries_ID);

            // Backward compat: if legacy single-child fields were empty,
            // fill them from the first child (kept for old screens).
            if (dto.Children != null && dto.Children.Count > 0)
            {
                if (string.IsNullOrEmpty(dto.ChildName))
                    dto.ChildName = dto.Children[0].ChildName;
                if (dto.ChildAge == 0 && dto.Children[0].ChildAge.HasValue)
                    dto.ChildAge = dto.Children[0].ChildAge.Value;
                if (string.IsNullOrEmpty(dto.PictureAddress))
                    dto.PictureAddress = dto.Children[0].PictureAddress;
            }

            var series = GetSeriesSummary(j.Job_ID, j.JobSeries_ID);
            dto.JobSeries_ID = series.Id;
            dto.SeriesOccurrenceIndex = series.Index;
            dto.SeriesTotalCount = series.Count;
            dto.SeriesTotalPayment = series.TotalPayment;
            dto.SeriesStartDate = series.StartDate;
            dto.SeriesEndDate = series.EndDate;
            dto.SeriesDays = series.Days;

            var crySummary = ComputeJobCrySummary(_db, j, dto.Children);
            dto.CryCount = crySummary.Total;
            dto.ChildCryCounts = crySummary.PerChild;

            // Workstream C: populate accepted extension minutes, effective end time, and pending/latest extension
            var extRows = JobExtensionHelper.LoadExtensionRows(_db, j.Job_ID);
            dto.ExtendedMinutes = extRows
                .Where(x => string.Equals(x.Status, "Accepted", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.AdditionalMinutes);
            dto.PendingExtension = extRows.FirstOrDefault(x => string.Equals(x.Status, "Pending", StringComparison.OrdinalIgnoreCase));
            dto.LatestExtension = extRows.FirstOrDefault();
            if (dto.SlotTimes != null && dto.SlotTimes.Any(st => st.EndTime.HasValue))
            {
                var baseEnd = dto.SlotTimes.Where(st => st.EndTime.HasValue).Max(st => st.EndTime.Value);
                var effective = j.JobDate.Date.Add(baseEnd).AddMinutes(dto.ExtendedMinutes);
                dto.EffectiveEndTime = effective.TimeOfDay.ToString(@"hh\:mm\:ss");
            }

            // Workstream A (Phase 3): populate babysitter task completions
            dto.TaskCompletions = JobTaskCompletionHelper.LoadCompletionsForJob(_db, j.Job_ID);

            return dto;
        }

        public int ConfirmJobsBulk(int sitterId, List<int> jobIds)
        {
            if (sitterId <= 0)
                throw new ArgumentException("Sitter ID must be a positive integer.");
            if (jobIds == null || jobIds.Count == 0)
                throw new ArgumentException("No jobs provided.");

            using (var tx = _db.Database.BeginTransaction())
            {
                try
                {
                    var helper = new BookingConsistencyHelper(_db);

                    // Acquire sitter lock before any validation
                    int lockResult = helper.AcquireSitterBookingLock(sitterId);
                    if (lockResult < 0)
                        throw new InvalidOperationException("Could not acquire sitter booking lock.");

                    // Reload all requested jobs after lock
                    var sitter = _db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
                    if (sitter == null)
                        throw new KeyNotFoundException("Sitter not found.");

                    string openStatus = JobStatus.Open.ToDisplayString();
                    var jobs = _db.Jobs.Where(j => jobIds.Contains(j.Job_ID) && !j.IsDeleted && j.Status == openStatus).ToList();
                    if (jobs.Count != jobIds.Count)
                        throw new InvalidOperationException("One or more jobs are no longer available.");

                    // Pre-load slots for all jobs
                    var batchSlotsByJob = new Dictionary<int, List<int>>();
                    foreach (var job in jobs)
                    {
                        var slots = _db.JobTimeSlots
                            .Where(js => js.Job_ID == job.Job_ID && js.Slot_ID.HasValue)
                            .Select(js => js.Slot_ID.Value)
                            .ToList();
                        batchSlotsByJob[job.Job_ID] = slots;
                    }

                    // Revalidate: each job against existing assignments
                    foreach (var job in jobs)
                    {
                        if (job.Parent_ID.HasValue && ParentSitterPreferenceHelper.IsSitterBlockedByParent(_db, job.Parent_ID.Value, sitterId))
                            throw new InvalidOperationException("You cannot confirm a booking with a parent who has blocked you.");
                        helper.ValidateJobAvailability(sitterId, job.JobDate, batchSlotsByJob[job.Job_ID], job.City, geoSourceJobId: job.Job_ID);

                        // Check series-wide conflicts for siblings not in this batch
                        if (job.JobSeries_ID.HasValue)
                        {
                            var seriesSiblings = _db.Jobs.Where(
                                j => j.JobSeries_ID == job.JobSeries_ID && !j.IsDeleted &&
                                     j.Status == openStatus && !jobIds.Contains(j.Job_ID)).ToList();
                            foreach (var sibling in seriesSiblings)
                            {
                                var siblingSlots = _db.JobTimeSlots
                                    .Where(js => js.Job_ID == sibling.Job_ID && js.Slot_ID.HasValue)
                                    .Select(js => js.Slot_ID.Value)
                                    .ToList();
                                if (helper.HasConflict(sitterId, sibling.JobDate, siblingSlots))
                                    throw new InvalidOperationException($"Series conflict with sibling job {sibling.Job_ID}.");
                            }
                        }
                    }

                    // Check every job against every other job in the batch
                    for (int i = 0; i < jobs.Count; i++)
                    {
                        for (int j = i + 1; j < jobs.Count; j++)
                        {
                            var job1 = jobs[i];
                            var job2 = jobs[j];
                            if (job1.JobDate == job2.JobDate)
                            {
                                var overlap = batchSlotsByJob[job1.Job_ID].Intersect(batchSlotsByJob[job2.Job_ID]).Any();
                                if (overlap)
                                    throw new InvalidOperationException($"Jobs {job1.Job_ID} and {job2.Job_ID} have overlapping slots on the same date.");
                            }
                        }
                    }

                    // Assign all requested jobs
                    foreach (var job in jobs)
                    {
                        ChildEligibilityHelper.ValidateChildrenForSitter(_db, sitterId, ChildEligibilityHelper.GetJobChildIds(_db, job), job.JobDate);
                        job.AssignedSitter_ID = sitterId;
                        job.Status = JobStatus.Assigned.ToDisplayString();
                    }

                    _db.SaveChanges();

                    // Mark this sitter's invitations as Accepted for the assigned jobs
                    foreach (var job in jobs)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE JobInvitation SET Status = 'Accepted', RespondedAt = @UtcNow " +
                            "WHERE Job_ID = @JobId AND Sitter_ID = @SitterId AND Status = 'Invited'",
                            new SqlParameter("@UtcNow", DateTime.UtcNow),
                            new SqlParameter("@JobId", job.Job_ID),
                            new SqlParameter("@SitterId", sitterId));
                    }

                    tx.Commit();
                    return jobs.Count;
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
        }

        public void ConfirmJob(int jobId, int sitterId)
        {
            if (jobId <= 0 || sitterId <= 0)
                throw new ArgumentException("Job ID and Sitter ID must be positive integers.");

            using (var tx = _db.Database.BeginTransaction())
            {
                try
                {
                    var helper = new BookingConsistencyHelper(_db);

                    // Acquire sitter lock before any validation
                    int lockResult = helper.AcquireSitterBookingLock(sitterId);
                    if (lockResult < 0)
                        throw new InvalidOperationException("Could not acquire sitter booking lock.");

                    // Reload job after lock
                    var sitter = _db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
                    if (sitter == null)
                        throw new KeyNotFoundException("Sitter not found.");

                    var job = _db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
                    if (job == null)
                        throw new KeyNotFoundException("Job not found.");

                    if (job.AssignedSitter_ID != null || job.Status != JobStatus.Open.ToDisplayString())
                        throw new InvalidOperationException("Job is no longer open.");

                    if (job.Parent_ID.HasValue && ParentSitterPreferenceHelper.IsSitterBlockedByParent(_db, job.Parent_ID.Value, sitterId))
                        throw new InvalidOperationException("You cannot confirm a booking with a parent who has blocked you.");

                    ChildEligibilityHelper.ValidateChildrenForSitter(_db, sitterId, ChildEligibilityHelper.GetJobChildIds(_db, job), job.JobDate);

                    // Revalidate conflict after lock
                    var jobSlots = _db.JobTimeSlots
                        .Where(js => js.Job_ID == job.Job_ID && js.Slot_ID.HasValue)
                        .Select(js => js.Slot_ID.Value)
                        .ToList();

                    helper.ValidateJobAvailability(sitterId, job.JobDate, jobSlots, job.City, geoSourceJobId: job.Job_ID);

                    // Check series-wide conflicts if this is a series job
                    if (job.JobSeries_ID.HasValue)
                    {
                        string clashDate = helper.FindSeriesConflictDate(sitterId, job.JobSeries_ID.Value, job.Job_ID);
                        if (clashDate != null)
                            throw new InvalidOperationException("That sitter now has a conflicting booking on " + clashDate + ".");
                    }

                    // Assign the sitter
                    job.AssignedSitter_ID = sitterId;
                    job.Status = JobStatus.Assigned.ToDisplayString();

                    // Phase 6: mark this sitter's invitation as Accepted
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE JobInvitation SET Status = 'Accepted', RespondedAt = @UtcNow " +
                        "WHERE Job_ID = @JobId AND Sitter_ID = @SitterId AND Status = 'Invited'",
                        new SqlParameter("@UtcNow", DateTime.UtcNow),
                        new SqlParameter("@JobId", jobId),
                        new SqlParameter("@SitterId", sitterId));

                    _db.SaveChanges();
                    tx.Commit();
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
        }

        public JobStatusUpdateResultDto UpdateJobStatus(int jobId, string requestedStatus, string currentRole, int currentUserId)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");

            string statusToSet = requestedStatus?.Trim();
            if (string.IsNullOrWhiteSpace(statusToSet))
            {
                statusToSet = JobStatus.InProgress.ToDisplayString();
            }

            var job = _db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");

            bool allowed = (currentRole == UserRole.Parent.ToDisplayString() && GuardianAccessHelper.ParentCanAccessJob(_db, currentUserId, job))
                        || (currentRole == UserRole.Sitter.ToDisplayString() && job.AssignedSitter_ID == currentUserId);
            if (!allowed)
                throw new UnauthorizedAccessException("Access denied: only the job's parent or assigned sitter can update its status.");

            // Validate status transitions
            if (string.Equals(statusToSet, JobStatus.SitterArrived.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                // ------------------------------------------------------------------
                // Transition A — Assigned → SitterArrived (sitter side only).
                // The sitter confirms arrival; the session does NOT start yet.
                // The parent must separately trigger In Progress (Transition B).
                // ------------------------------------------------------------------
                if (currentRole != UserRole.Sitter.ToDisplayString() || job.AssignedSitter_ID != currentUserId)
                    throw new UnauthorizedAccessException("Only the assigned babysitter can confirm arrival.");

                if (job.Status != JobStatus.Assigned.ToDisplayString() &&
                    !string.Equals(job.Status, "Confirmed", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Arrival can only be confirmed for an assigned job.");
                }

                job.Status = JobStatus.SitterArrived.ToDisplayString();
            }
            else if (string.Equals(statusToSet, JobStatus.Cancelled.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                     && string.Equals(job.Status, JobStatus.SitterArrived.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                // ------------------------------------------------------------------
                // Transition D — SitterArrived → Cancelled (parent or sitter).
                // The parent who booked the sitter must be able to cancel from
                // SitterArrived too (e.g. they changed their mind before starting),
                // not just the sitter backing out because the parent never
                // confirmed. Deliberately placed BEFORE the In Progress branch so
                // the B1/B2 conflict guards (which only apply to starting a session)
                // never run.
                // ------------------------------------------------------------------
                bool isSitter = currentRole == UserRole.Sitter.ToDisplayString()
                    && job.AssignedSitter_ID == currentUserId;
                bool isParent = currentRole == UserRole.Parent.ToDisplayString()
                    && GuardianAccessHelper.ParentCanAccessJob(_db, currentUserId, job);
                if (!isSitter && !isParent)
                {
                    throw new UnauthorizedAccessException(
                        "Only the job's parent or assigned sitter can cancel this booking.");
                }

                job.Status = JobStatus.Cancelled.ToDisplayString();
                _db.SaveChanges();

                // Role-aware audit + notification: either participant may cancel
                // from SitterArrived, so record WHO cancelled and notify only
                // the other party (matches the existing raw-SQL audit pattern).
                string cancelReason = isSitter
                    ? "Sitter cancelled - parent did not confirm arrival"
                    : "Parent cancelled - before session start";

                _db.Database.ExecuteSqlCommand(
                    "UPDATE Job SET CancellationReason = @p0, CancelledAt = @p1 " +
                    "WHERE Job_ID = @p2",
                    cancelReason,
                    DateTime.UtcNow, job.Job_ID);

                if (isSitter && job.Parent_ID.HasValue)
                {
                    // Sitter backed out — tell the parent to rebook.
                    _notificationService.CreateNotification(new NotificationDto
                    {
                        UserId = job.Parent_ID.Value,
                        UserRole = "Parent",
                        Message = "Your babysitter has cancelled the booking because " +
                                  "you did not confirm their arrival. Please rebook.",
                        Type = "SitterCancelledNoConfirm",
                        IsRead = false
                    });
                }
                else if (isParent && job.AssignedSitter_ID.HasValue)
                {
                    // Parent changed their mind before the session started.
                    _notificationService.CreateNotification(new NotificationDto
                    {
                        UserId = job.AssignedSitter_ID.Value,
                        UserRole = "Sitter",
                        Message = "The parent has cancelled this booking before the " +
                                  "session started.",
                        Type = "ParentCancelled",
                        IsRead = false
                    });
                }

                // Phase 5/6: a cancelled job is AUTHORITATIVE over monitoring — end any
                // Active session of this job and cancel its still-active cry incidents
                // (reason JobCancelled). Best-effort with tracing: the monitoring hook
                // must never mask the successful cancellation the caller asked for, and
                // the escalation sweep re-checks the job status before notifying anyway.
                TryCancelMonitoringForTerminalJob(job.Job_ID, CryIncidentService.CancelJobCancelled, currentUserId, currentRole);

                return new JobStatusUpdateResultDto
                {
                    Message = "Booking cancelled.",
                    JobId = job.Job_ID,
                    Status = job.Status,
                    AssignedSitterId = job.AssignedSitter_ID,
                    ParentId = job.Parent_ID
                };
            }
            else if (string.Equals(statusToSet, JobStatus.InProgress.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                if (EnumExtensions.IsTerminalJobStatus(job.Status))
                {
                    throw new InvalidOperationException("Cannot start session: Job has already ended.");
                }
                if (job.AssignedSitter_ID == null)
                {
                    throw new InvalidOperationException("Cannot start session: No babysitter has been assigned to this job.");
                }

                // ------------------------------------------------------------------
                // Role gating for the session start (workflow redesign):
                //   - If the job is SitterArrived, ONLY the parent may start it.
                //   - A sitter can no longer start the session themselves once
                //     arrival has been confirmed (they must wait for the parent).
                // ------------------------------------------------------------------
                bool isParentCaller = currentRole == UserRole.Parent.ToDisplayString();
                bool sitterArrived = string.Equals(job.Status, JobStatus.SitterArrived.ToDisplayString(), StringComparison.OrdinalIgnoreCase);

                if (sitterArrived && !isParentCaller)
                {
                    throw new UnauthorizedAccessException("Only the parent can start the session after arrival is confirmed.");
                }

                // A session that is already in progress is not started again.
                // Do not re-validate the time window for this request.
                if (string.Equals(job.Status, JobStatus.InProgress.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("This session has already started.");
                }

                // Assemble the scheduled window on the Job's calendar day
                // (Pakistan local time). The guard applies only to the first
                // transition into In Progress.
                DateTime pkNow = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
                    DateTime.UtcNow, "Pakistan Standard Time");
                DateTime jobDay = job.JobDate.Date;

                var scheduledSlots = _db.JobTimeSlots
                    .Where(jts => jts.Job_ID == job.Job_ID && jts.Slot_ID != null)
                    .Select(jts => new { jts.TimeSlot.StartTime, jts.TimeSlot.EndTime })
                    .ToList();

                TimeSpan? earliestStart = scheduledSlots
                    .Where(slot => slot.StartTime.HasValue && slot.EndTime.HasValue)
                    .Select(slot => slot.StartTime.Value)
                    .OrderBy(time => time)
                    .FirstOrDefault();
                TimeSpan? latestEnd = scheduledSlots
                    .Where(slot => slot.StartTime.HasValue && slot.EndTime.HasValue)
                    .Select(slot => slot.EndTime.Value)
                    .OrderByDescending(time => time)
                    .FirstOrDefault();

                if (earliestStart.HasValue && latestEnd.HasValue)
                {
                    DateTime windowOpen = jobDay + earliestStart.Value.Add(TimeSpan.FromMinutes(-30));
                    DateTime windowClose = jobDay + latestEnd.Value.Add(TimeSpan.FromMinutes(30));

                    if (pkNow < windowOpen || pkNow > windowClose)
                    {
                        throw new InvalidOperationException(
                            $"This session is scheduled for {earliestStart.Value:hh\\:mm}–{latestEnd.Value:hh\\:mm} " +
                            $"on {jobDay:yyyy-MM-dd} (Pakistan time). You're outside the allowed start window.");
                    }
                }

                // ------------------------------------------------------------------
                // WARNING: Transition C — legacy direct Assigned → In Progress.
                // This bypasses the sitter-arrival + parent-confirmation flow and is
                // kept ONLY as a fallback. It should be REMOVED once the
                // sitter("I have reached") + parent("Start Session") flow is
                // verified end-to-end.
                // ------------------------------------------------------------------

                // ------------------------------------------------------------------
                // Start-session conflict guard.
                // Keyed on the job's ASSIGNED SITTER (not the caller) so a parent-
                // triggered start is guarded exactly like a sitter-triggered one.
                // Raw SQL matches the JobInvitation / UserSessions access pattern
                // already used in this file.
                //
                // DOCUMENTED GAP (B3): availability-clash validation is NOT
                // implemented in this pass — there is no hire-time availability
                // enforcement to reuse, so starting a session whose slot the sitter
                // never published is still permitted.
                // ------------------------------------------------------------------
                int sitterIdForCheck = job.AssignedSitter_ID.Value;

                try
                {
                    // B1: another session belonging to this sitter is still running.
                    int runningElsewhere = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1)
                          FROM Job
                          WHERE AssignedSitter_ID = @p0
                            AND Status = 'In Progress'
                            AND Job_ID <> @p1
                            AND IsDeleted = 0",
                        sitterIdForCheck, job.Job_ID).FirstOrDefault();

                    if (runningElsewhere > 0)
                    {
                        throw new InvalidOperationException(
                            "You cannot start a new session while another session is still in progress.");
                    }

                    // B2: 30-minute travel buffer after the most recent completed job.
                    // PREFER the ACTUAL SessionEndedAt (the real end stamped at
                    // In Progress -> Completed). Only fall back to the scheduled
                    // JobDate + last-slot EndTime for legacy rows that predate the
                    // workflow redesign (SessionEndedAt is NULL). Without this, a
                    // parent who ends early (09:12) still computes the scheduled end
                    // (e.g. 16:00) -> DATEDIFF goes negative -> the sitter is told to
                    // "wait 402 more minutes".
                    const string recentCompletionSubquery = @"
                              SELECT COALESCE(
                                         j.SessionEndedAt,
                                         DATEADD(
                                             MINUTE,
                                             DATEDIFF(MINUTE, 0, (
                                                 SELECT MAX(ts.EndTime)
                                                 FROM JobTimeSlot jts
                                                 INNER JOIN TimeSlot ts ON ts.Slot_ID = jts.Slot_ID
                                                 WHERE jts.Job_ID = j.Job_ID
                                                   AND jts.Slot_ID IS NOT NULL
                                             )),
                                             CAST(j.JobDate AS DATETIME)
                                         )
                                     ) AS JobEnd
                              FROM Job j
                              WHERE j.AssignedSitter_ID = @p0
                                AND j.Status = 'Completed'
                                AND j.IsDeleted = 0
                                AND j.JobDate IS NOT NULL";

                    // Two-step (count, then read) so a 'no match' result can never be
                    // confused with a real elapsed-seconds value of zero.
                    int recentCompletions = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(1) FROM (" + recentCompletionSubquery + @") t
                          WHERE t.JobEnd IS NOT NULL
                            AND t.JobEnd > DATEADD(MINUTE, -30, GETDATE())",
                        sitterIdForCheck).FirstOrDefault();

                    if (recentCompletions > 0)
                    {
                        // A matching row is guaranteed, so this scalar cannot be NULL.
                        int secondsSinceLastEnd = _db.Database.SqlQuery<int>(
                            "SELECT TOP 1 DATEDIFF(SECOND, t.JobEnd, GETDATE()) FROM (" + recentCompletionSubquery + @") t
                              WHERE t.JobEnd IS NOT NULL
                                AND t.JobEnd > DATEADD(MINUTE, -30, GETDATE())
                              ORDER BY t.JobEnd DESC",
                            sitterIdForCheck).FirstOrDefault();

                        // Wait time is rounded UP so the sitter is never invited to
                        // retry a moment too early.
                        int remainingMinutes = (int)Math.Ceiling((30 * 60 - secondsSinceLastEnd) / 60.0);
                        if (remainingMinutes < 1)
                        {
                            remainingMinutes = 1;
                        }

                        throw new InvalidOperationException(
                            $"You finished your previous job less than 30 minutes ago. Please wait {remainingMinutes} more minutes.");
                    }
                }
                catch (InvalidOperationException)
                {
                    // Schedule conflict — surfaces as a clean 400 via JobsController.
                    throw;
                }
                catch (Exception ex)
                {
                    // A guard infrastructure failure must not be mistaken for a
                    // status-transition failure; still a 400 per the existing contract.
                    throw new InvalidOperationException("Could not verify your schedule for conflicts. Please try again.", ex);
                }

                job.Status = JobStatus.InProgress.ToDisplayString();
                // Record the actual session start time so live timers are
                // driven by SessionStartedAt, not the scheduled JobDate.
                // Local time (not UtcNow): every other timestamp in this app
                // (JobDate, CreatedAt, CancelledAt) is local, and the JSON is
                // serialised without a "Z" suffix, so a UTC value would be
                // parsed by the browser as local and shift the clock by the
                // timezone offset (PKT = UTC+5).
                job.SessionStartedAt = DateTime.Now;
            }
            else
            {
                if (EnumExtensions.IsTerminalJobStatus(job.Status))
                {
                    throw new InvalidOperationException($"Cannot update status: Job is already {job.Status}.");
                }
                job.Status = statusToSet;
                if (string.Equals(job.Status, JobStatus.Completed.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                {
                    // Record the actual session end time alongside
                    // SessionStartedAt. Local time — see the note on the
                    // SessionStartedAt assignment above.
                    job.SessionEndedAt = DateTime.Now;
                }
            }

            _db.SaveChanges();

            // Phase 5/6: a job that is no longer In Progress must stop monitoring too.
            // "Completed" AND "Cancelled" are both terminal here: end the Active
            // session(s) of this job and cancel its unresolved cry incidents (reason
            // JobCompleted / JobCancelled), so no alert keeps escalating after the
            // sitting ended or the booking was called off.
            //
            // This must cover EVERY path that can reach a terminal status, not just
            // the SitterArrived -> Cancelled branch above: the generic transition
            // below also allows In Progress -> Cancelled, and without this hook the
            // sitter's session stayed Active and the cry incident kept escalating
            // after the parent had cancelled the booking.
            if (string.Equals(job.Status, JobStatus.Completed.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                TryCancelMonitoringForTerminalJob(job.Job_ID, CryIncidentService.CancelJobCompleted, currentUserId, currentRole);
            }
            else if (string.Equals(job.Status, JobStatus.Cancelled.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                TryCancelMonitoringForTerminalJob(job.Job_ID, CryIncidentService.CancelJobCancelled, currentUserId, currentRole);
            }

            // Late-cascade check when Completed (Rule F, H, I)
            if (string.Equals(job.Status, JobStatus.Completed.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                string assignedStatus = JobStatus.Assigned.ToDisplayString();

                var nextJob = _db.Jobs
                    .Where(j => !j.IsDeleted
                             && j.AssignedSitter_ID == job.AssignedSitter_ID
                             && j.Job_ID != job.Job_ID
                             && j.Status == assignedStatus
                             && DbFunctions.TruncateTime(j.JobDate) == DbFunctions.TruncateTime(DateTime.Today))
                    .OrderBy(j => j.JobDate)
                    .FirstOrDefault();

                if (nextJob != null)
                {
                    var firstSlotId = _db.JobTimeSlots
                        .Where(js => js.Job_ID == nextJob.Job_ID && js.Slot_ID.HasValue)
                        .Select(js => js.Slot_ID.Value)
                        .OrderBy(id => id)
                        .FirstOrDefault();

                    var firstSlotTime = _db.TimeSlots
                        .Where(ts => ts.Slot_ID == firstSlotId)
                        .Select(ts => ts.StartTime)
                        .FirstOrDefault();

                    var actualEndTime = DateTime.Now.TimeOfDay;
                    if (firstSlotTime.HasValue)
                    {
                        var gap = firstSlotTime.Value - actualEndTime;
                        if (gap < TimeSpan.FromMinutes(30))
                        {
                            nextJob.Status = JobStatus.Cancelled.ToDisplayString();
                            _db.SaveChanges();

                            // Raw SQL for the new columns
                            _db.Database.ExecuteSqlCommand(
                                "UPDATE Job SET CancellationReason = @p0, CancelledAt = @p1 WHERE Job_ID = @p2",
                                "Previous session ran late", DateTime.UtcNow, nextJob.Job_ID);

                            // Lockout: sitter resumes 3 hours from now
                            var lockedUntil = DateTime.UtcNow.AddHours(3);
                            _db.Database.ExecuteSqlCommand(
                                "UPDATE Babysitter SET SitterLockedUntil = @p0 WHERE Sitter_ID = @p1",
                                lockedUntil, nextJob.AssignedSitter_ID);

                            // Notify parent
                            if (nextJob.Parent_ID.HasValue)
                            {
                                _notificationService.CreateNotification(new NotificationDto
                                {
                                    UserId = nextJob.Parent_ID.Value,
                                    UserRole = "Parent",
                                    Message = "Your upcoming booking was cancelled because the previous session ran late. Please rebook.",
                                    Type = "LateCancellation",
                                    IsRead = false
                                });
                            }

                            // Notify sitter
                            if (nextJob.AssignedSitter_ID.HasValue)
                            {
                                _notificationService.CreateNotification(new NotificationDto
                                {
                                    UserId = nextJob.AssignedSitter_ID.Value,
                                    UserRole = "Sitter",
                                    Message = "Your next booking was cancelled. Resume bookings in 3 hours.",
                                    Type = "LateCancellation",
                                    IsRead = false
                                });
                            }
                        }
                    }
                }
            }
            else if (string.Equals(job.Status, JobStatus.Cancelled.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                // Part C: notify on any other job cancellation
                if (job.Parent_ID.HasValue)
                {
                    _notificationService.CreateNotification(new NotificationDto
                    {
                        UserId = job.Parent_ID.Value,
                        UserRole = "Parent",
                        Message = "Your job was cancelled.",
                        Type = "JobCancellation",
                        IsRead = false
                    });
                }

                if (job.AssignedSitter_ID.HasValue)
                {
                    _notificationService.CreateNotification(new NotificationDto
                    {
                        UserId = job.AssignedSitter_ID.Value,
                        UserRole = "Sitter",
                        Message = "Your job assignment was cancelled.",
                        Type = "JobCancellation",
                        IsRead = false
                    });
                }
            }

            // Workflow redesign notifications:
            // - SitterArrived: tell the parent to confirm the session start.
            // - In Progress: tell the sitter the parent confirmed.
            if (string.Equals(job.Status, JobStatus.SitterArrived.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                if (job.Parent_ID.HasValue)
                {
                    _notificationService.CreateNotification(new NotificationDto
                    {
                        UserId = job.Parent_ID.Value,
                        UserRole = "Parent",
                        Message = $"Your babysitter has arrived at {job.City}. Please confirm to start the session.",
                        Type = "SitterArrived",
                        IsRead = false
                    });
                }
            }
            else if (string.Equals(job.Status, JobStatus.InProgress.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                if (job.AssignedSitter_ID.HasValue)
                {
                    _notificationService.CreateNotification(new NotificationDto
                    {
                        UserId = job.AssignedSitter_ID.Value,
                        UserRole = "Sitter",
                        Message = "The parent has confirmed. Session started.",
                        Type = "SessionStarted",
                        IsRead = false
                    });
                }
            }

            return new JobStatusUpdateResultDto
            {
                Message = "Job status updated.",
                JobId = job.Job_ID,
                Status = job.Status,
                AssignedSitterId = job.AssignedSitter_ID,
                ParentId = job.Parent_ID
            };
        }
        /// <summary>
        /// Phase 8D — "Notify Parent I Can't Come".
        ///
        /// A sitter may release ONE day of a series (not the whole series).
        /// Guards, in order:
        ///   1. the job must exist and not be soft-deleted
        ///   2. caller must be a Sitter AND the assigned sitter for that day
        ///   3. the day must still be Assigned / Confirmed
        ///   4. at least 3 hours of notice before the first slot (Pakistan time)
        ///   5. the sitter has not already declined 3 days in this series
        ///
        /// On success the day is released back to Open and both the parent and
        /// the sitter are notified. JobInvitation is not an EDMX entity, so it is
        /// read and written with raw SQL (same pattern as ConfirmJob /
        /// TerminateSeries already in this file).
        /// </summary>
        public Task<(bool Success, string Message)> DeclineDayAsync(
            int jobId, int sitterId, string currentRole)
        {
            if (jobId <= 0)
                return Task.FromResult((false, "Job ID must be a positive integer."));

            // 1 — fetch
            var job = _db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                return Task.FromResult((false, "Job not found."));

            // 2 — RBAC + IDOR
            if (currentRole != UserRole.Sitter.ToDisplayString()
                || job.AssignedSitter_ID == null
                || job.AssignedSitter_ID.Value != sitterId)
            {
                return Task.FromResult((false, "Not authorized."));
            }

            // 3 — lifecycle state. Only a day that has not started/ended/cancelled
            // can be released; anything else is refused.
            // "Confirmed" is accepted by the frontend and the DB (BookingStatus
            // maps it) but has no JobStatus enum member, so it is matched as a
            // literal here.
            string assigned = JobStatus.Assigned.ToDisplayString();
            string confirmed = "Confirmed";
            if (!string.Equals(job.Status, assigned, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(job.Status, confirmed, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult((false, "This day can no longer be declined."));
            }

            // 4 — 3 hours of notice, Pakistan local time. Mirrors the existing
            // session-window guard in UpdateJobStatus (pkNow conversion above).
            DateTime pkNow = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
                DateTime.UtcNow, "Pakistan Standard Time");

            var scheduledSlots = _db.JobTimeSlots
                .Where(jts => jts.Job_ID == job.Job_ID && jts.Slot_ID != null)
                .Select(jts => new { jts.TimeSlot.StartTime, jts.TimeSlot.EndTime })
                .ToList();

            TimeSpan? earliestStart = scheduledSlots
                .Where(slot => slot.StartTime.HasValue && slot.EndTime.HasValue)
                .Select(slot => slot.StartTime.Value)
                .OrderBy(time => time)
                .FirstOrDefault();

            if (earliestStart.HasValue)
            {
                DateTime jobDay = job.JobDate.Date;
                DateTime slotStart = jobDay + earliestStart.Value;
                DateTime declineCutoff = slotStart.AddHours(-3);

                if (pkNow > declineCutoff)
                {
                    return Task.FromResult((false,
                        "You can only decline at least 3 hours before the session start time."));
                }
            }

            // 5 — frequency cap: max 3 declines per series per sitter.
            // Single-day jobs have no series, so the cap does not apply.
            int declinedCount = 0;
            if (job.JobSeries_ID.HasValue)
            {
                declinedCount = _db.Database
                    .SqlQuery<int>(
                        "SELECT COUNT(1) FROM JobInvitation " +
                        "WHERE Sitter_ID = @p0 AND Status = 'Declined' " +
                        "  AND Job_ID IN (SELECT Job_ID FROM Job " +
                        "                 WHERE JobSeries_ID = @p1 AND IsDeleted = 0)",
                        sitterId, job.JobSeries_ID.Value)
                    .FirstOrDefault();

                if (declinedCount >= 3)
                {
                    return Task.FromResult((false,
                        "You have already declined 3 days in this series."));
                }
            }

            // Capture the values the notifications need BEFORE the release
            // clears AssignedSitter_ID.
            int releasedSitterId = sitterId;
            string sitterName = _db.Babysitters
                .Where(b => b.Sitter_ID == sitterId)
                .Select(b => b.FullName)
                .FirstOrDefault() ?? "Your sitter";
            int? parentId = job.Parent_ID;
            DateTime jobDate = job.JobDate;
            int? occurrenceIndex = job.SeriesOccurrenceIndex;
            int? seriesId = job.JobSeries_ID;
            int seriesTotal = seriesId.HasValue
                ? _db.Jobs.Count(j => j.JobSeries_ID == seriesId.Value && !j.IsDeleted)
                : 0;

            // 6 — release the day back to Open (D2).
            job.Status = JobStatus.Open.ToDisplayString();
            job.AssignedSitter_ID = null;
            _db.SaveChanges();

            // CancellationReason / CancelledAt are not in the EDMX model, so they
            // are written with raw SQL (same pattern as TerminateSeries).
            _db.Database.ExecuteSqlCommand(
                "UPDATE Job SET CancellationReason = @p0, CancelledAt = @p1 WHERE Job_ID = @p2",
                "Sitter unavailable", DateTime.Now, job.Job_ID);

            // Mark the invitation Declined. JobInvitation is not mapped.
            _db.Database.ExecuteSqlCommand(
                "UPDATE JobInvitation SET Status = 'Declined', RespondedAt = @p0 " +
                "WHERE Job_ID = @p1 AND Sitter_ID = @p2",
                DateTime.Now, job.Job_ID, releasedSitterId);

            // 7 — notify the parent (D4 / D3).
            if (parentId.HasValue)
            {
                string dayPart = occurrenceIndex.HasValue
                    ? $" (Day {occurrenceIndex.Value} of {seriesTotal})"
                    : string.Empty;
                _notificationService.CreateNotification(new NotificationDto
                {
                    UserId = parentId.Value,
                    UserRole = "Parent",
                    Message = $"{sitterName} can't come on {jobDate:dd MMM yyyy}{dayPart}. " +
                              "This day is now Open.",
                    Type = "SitterDeclinedDay",
                    IsRead = false
                }, job.Job_ID);
            }

            // 8 — confirm back to the sitter.
            int remaining = 2 - declinedCount;
            _notificationService.CreateNotification(new NotificationDto
            {
                UserId = releasedSitterId,
                UserRole = "Sitter",
                Message = $"You declined {jobDate:dd MMM yyyy}. " +
                          (seriesId.HasValue
                              ? $"{remaining} declines remaining in this series."
                              : "This booking is now open to other sitters."),
                Type = "DayDeclineConfirmed",
                IsRead = false
            }, job.Job_ID);

            return Task.FromResult((true, "Parent notified. Day released back to Open."));
        }

        public IEnumerable<SitterAssignedJobDto> GetSitterJobs(int sitterId)
        {
            if (sitterId <= 0)
                throw new ArgumentException("Sitter ID must be a positive integer.");

            ExpireStaleJobs(sitterId: sitterId);

            string parentRole = UserRole.Parent.ToDisplayString();
            var rawJobs = _db.Jobs
                .Where(j => j.AssignedSitter_ID == sitterId && !j.IsDeleted)
                .Select(j => new
                {
                    j.Job_ID,
                    j.Title,
                    j.JobDate,
                    j.Status,
                    j.Payment,
                    j.City,
                    j.SessionStartedAt,
                    j.SessionEndedAt,
                    j.JobSeries_ID,
                    j.SeriesOccurrenceIndex,
                    ChildName = j.Child != null ? (j.Child.IsDeleted ? "Deactivated Child" : j.Child.ChildName) : null,
                    ChildAge = (j.Child != null && j.Child.DOB != null) ? (DbFunctions.DiffYears(j.Child.DOB, DateTime.Now) ?? 0) : 0,
                    ParentName = j.Parent != null ? (j.Parent.IsDeleted ? "Deactivated Parent" : j.Parent.FullName) : null,
                    ParentPhone = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.PhoneNumber : null,
                    ParentAddress = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.Address : null,
                    ParentPic = (j.Parent != null && !j.Parent.IsDeleted) ? j.Parent.PictureAddress : null,
                    ParentRating = _db.Reviews
                        .Where(r => !r.IsDeleted && r.ReviewFor_ID == j.Parent_ID && r.ReviewForRole == parentRole)
                        .Average(r => (decimal?)r.Rating) ?? 0,
                    SlotTimes = _db.JobTimeSlots
                        .Where(js => js.Job_ID == j.Job_ID)
                        .Select(js => new { StartTime = js.TimeSlot.StartTime, EndTime = js.TimeSlot.EndTime })
                        .ToList()
                })
                .ToList();

            var jobs = rawJobs.Select(j => new SitterAssignedJobDto
            {
                Job_ID = j.Job_ID,
                Title = j.Title,
                JobDate = j.JobDate,
                Status = j.Status,
                Payment = j.Payment,
                City = j.City,
                ChildName = j.ChildName,
                ChildAge = j.ChildAge,
                ParentName = j.ParentName,
                ParentPhone = j.ParentPhone,
                ParentAddress = j.ParentAddress,
                ParentPic = j.ParentPic,
                ParentRating = j.ParentRating,
                SessionStartedAt = j.SessionStartedAt,
                SessionEndedAt = j.SessionEndedAt,
                JobSeries_ID = j.JobSeries_ID,
                SeriesOccurrenceIndex = j.SeriesOccurrenceIndex,
                SlotTimes = j.SlotTimes.Select(st => new ParentJobSlotTimeDto
                {
                    StartTime = st.StartTime,
                    EndTime = st.EndTime
                }).ToList()
            }).ToList();

            // Phase 6 multi-child: attach the full child list per job.
            // Assigned here (not inside the LINQ projection above) because
            // GetJobChildren issues raw SQL and would cause an N+1 query per
            // job that EF6 cannot translate. SitterAssignedJobDto is a
            // reference type, so mutating the materialised elements is
            // visible to the caller.
            foreach (var dto in jobs)
            {
                dto.Children = GetJobChildren(dto.Job_ID);
                var series = GetSeriesSummary(dto.Job_ID, dto.JobSeries_ID);
                dto.SeriesTotalCount = series.Count;
                dto.SeriesTotalPayment = series.TotalPayment;
            }

            return jobs;
        }

        /// <summary>
        /// Gets the currently relevant job for the authenticated user.
        /// </summary>
        /// <remarks>
        /// PURPOSE:
        /// Supplies the frontend with the user's current job state so the
        /// active-job screen can render. Consumed by GET api/jobs/active
        /// (JobsController.GetActiveJobForSitter) and, on the React side, by
        /// the active-job / cry-detection screens.
        ///
        /// BUSINESS RULE — status priority (highest first):
        ///   1. InProgress    — job under way.
        ///   2. SitterArrived — sitter confirmed arrival, parent has not started
        ///      the job yet (Phase 1 Fix A: this state was previously invisible
        ///      here, so the sitter lost sight of the job at the exact moment of
        ///      arrival).
        ///   3. Assigned + today's date — accepted but not yet started.
        ///
        /// SECURITY:
        /// currentUserId comes from the authenticated server session (claims),
        /// never from the client request body. A sitter may only read their own
        /// job (IDOR guard below); a parent only their own jobs.
        ///
        /// IMPORTANT — NOT a monitoring grant:
        /// Returning a job here does NOT authorize Child Monitoring. Future
        /// monitoring authorization (MonitoringAccess) requires ALL of:
        ///   AssignedSitter == currentUser
        ///   AND Job.Status == InProgress
        ///   AND the child belongs to JobChildren(job).
        /// Monitoring must never be authorized from SitterArrived.
        /// </remarks>
        public ActiveJobResultDto GetActiveJob(string currentRole, int currentUserId, int? requestedBabysitterId)
        {
            var query = _db.Jobs.Where(j => !j.IsDeleted);

            string sitterRole = UserRole.Sitter.ToDisplayString();
            string parentRole = UserRole.Parent.ToDisplayString();

            if (currentRole == sitterRole)
            {
                int sitterId = requestedBabysitterId.HasValue && requestedBabysitterId.Value > 0 ? requestedBabysitterId.Value : currentUserId;
                if (sitterId != currentUserId)
                    throw new UnauthorizedAccessException("Access denied: you may only view your own active job.");

                query = query.Where(j => j.AssignedSitter_ID == sitterId);
            }
            else if (currentRole == parentRole)
            {
                var accessibleJobIds = GuardianAccessHelper.GetAccessibleJobIds(_db, currentUserId);
                query = query.Where(j => j.Parent_ID == currentUserId || accessibleJobIds.Contains(j.Job_ID));
            }
            else
            {
                if (requestedBabysitterId.HasValue && requestedBabysitterId.Value > 0)
                {
                    query = query.Where(j => j.AssignedSitter_ID == requestedBabysitterId.Value);
                }
                else
                {
                    throw new ArgumentException("User identity could not be verified.");
                }
            }

            var today = DateTime.Today;
            string inProgressStatus = JobStatus.InProgress.ToDisplayString();
            // KNOWN DATA CONVENTION CONFLICT (resolved deliberately here):
            // ToDisplayString() renders InProgress as "In Progress" (with a
            // space) and current backend writers (JobService status
            // transitions) store that spelling, but legacy rows already in the
            // database carry the plain enum name "InProgress" (no space) —
            // verified against live data during Phase 1 smoke testing. Both
            // spellings are matched below so neither generation of data
            // disappears from the active-job screen. SQL Server's default
            // collation makes the comparison case-insensitive; only the space
            // differs. Do NOT "simplify" this to one spelling without a data
            // migration AND a review of every other status reader
            // (AvailabilityService, BidService, JobInvitationService,
            // MatchingService all compare Job.Status too).
            string inProgressLegacyStatus = JobStatus.InProgress.ToString();
            string sitterArrivedStatus = JobStatus.SitterArrived.ToDisplayString();
            string assignedStatus = JobStatus.Assigned.ToDisplayString();

            // Which jobs count as "active" (Phase 1 Fix A):
            // - InProgress: always visible, highest priority.
            // - SitterArrived: visible WITHOUT a date window. The sitter has
            //   physically arrived, so the job must stay visible even if it
            //   runs past midnight; it disappears only by transitioning to
            //   InProgress / Completed / Cancelled.
            // - Assigned: only for today's date (existing behaviour preserved),
            //   so stale accepted jobs from previous days do not pollute the
            //   active-job screen.
            //
            // SECURITY NOTE: seeing a SitterArrived job here does NOT grant
            // monitoring permission — monitoring remains restricted to
            // InProgress by its own authorization layer (see method remarks).
            var job = query
                .Where(j =>
                    j.Status == inProgressStatus ||
                    j.Status == inProgressLegacyStatus ||
                    j.Status == sitterArrivedStatus ||
                    (j.Status == assignedStatus && DbFunctions.TruncateTime(j.JobDate) == today))
                // Priority: InProgress (true sorts above false in SQL) then
                // SitterArrived, then most recent job id.
                .OrderByDescending(j => j.Status == inProgressStatus || j.Status == inProgressLegacyStatus)
                .ThenByDescending(j => j.Status == sitterArrivedStatus)
                .ThenByDescending(j => j.Job_ID)
                .FirstOrDefault();

            if (job == null)
                return null;

            int childAge = 0;
            if (job.Child?.DOB != null)
            {
                childAge = DateTime.Now.Year - job.Child.DOB.Year;
                if (DateTime.Now < job.Child.DOB.AddYears(childAge)) childAge--;
            }

            var slotTimes = _db.JobTimeSlots
                .Where(js => js.Job_ID == job.Job_ID)
                .Select(js => new ParentJobSlotTimeDto { StartTime = js.TimeSlot.StartTime, EndTime = js.TimeSlot.EndTime })
                .ToList();

            var slotIds = _db.JobTimeSlots
                .Where(js => js.Job_ID == job.Job_ID)
                .Select(js => js.Slot_ID)
                .ToList();

            var parentRating = _db.Reviews
                .Where(r => !r.IsDeleted && r.ReviewFor_ID == job.Parent_ID && r.ReviewForRole == parentRole)
                .Average(r => (decimal?)r.Rating) ?? 0;

            var sitterRating = _db.Reviews
                .Where(r => !r.IsDeleted && r.ReviewFor_ID == job.AssignedSitter_ID && r.ReviewForRole == sitterRole)
                .Average(r => (decimal?)r.Rating) ?? 0;

            string parentName = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.FullName : "Deactivated Parent";
            string childName = (job.Child != null && !job.Child.IsDeleted) ? job.Child.ChildName : "Unknown Child";

            var activeExtRows = JobExtensionHelper.LoadExtensionRows(_db, job.Job_ID);
            int activeExtMin = activeExtRows
                .Where(x => string.Equals(x.Status, "Accepted", StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.AdditionalMinutes);
            string activeEffectiveEnd = null;
            if (slotTimes != null && slotTimes.Any(st => st.EndTime.HasValue))
            {
                var baseEnd = slotTimes.Where(st => st.EndTime.HasValue).Max(st => st.EndTime.Value);
                activeEffectiveEnd = job.JobDate.Date.Add(baseEnd).AddMinutes(activeExtMin).TimeOfDay.ToString(@"hh\:mm\:ss");
            }

            var activeChildren = GetJobChildren(job.Job_ID);
            var activeCrySummary = ComputeJobCrySummary(_db, job, activeChildren);

            return new ActiveJobResultDto
            {
                Job_ID = job.Job_ID,
                jobId = job.Job_ID,
                Parent_ID = job.Parent_ID,
                parentId = job.Parent_ID,
                Child_ID = job.Child_ID,
                childId = job.Child_ID,
                Title = job.Title,
                Description = job.Description,
                JobDate = job.JobDate,
                Status = job.Status,
                Payment = job.Payment,
                City = job.City,
                ParentName = parentName,
                parentName = parentName,
                ParentAddress = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.Address : null,
                ParentPhone = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.PhoneNumber : null,
                ParentPic = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.PictureAddress : null,
                ParentRating = parentRating,
                ChildName = childName,
                childName = childName,
                ChildAge = childAge,
                Gender = (job.Child != null && !job.Child.IsDeleted) ? job.Child.Gender : null,
                PictureAddress = (job.Child != null && !job.Child.IsDeleted) ? job.Child.PictureAddress : null,
                AssignedSitter_ID = job.AssignedSitter_ID,
                sitterId = job.AssignedSitter_ID,
                SitterName = (job.Babysitter != null && !job.Babysitter.IsDeleted) ? job.Babysitter.FullName : null,
                SitterPicture = (job.Babysitter != null && !job.Babysitter.IsDeleted) ? job.Babysitter.PictureAddress : null,
                SitterPhone = (job.Babysitter != null && !job.Babysitter.IsDeleted) ? job.Babysitter.PhoneNumber : null,
                SitterRating = sitterRating,
                SlotTimes = slotTimes,
                SlotIds = slotIds,
                ExtendedMinutes = activeExtMin,
                EffectiveEndTime = activeEffectiveEnd,
                PendingExtension = activeExtRows.FirstOrDefault(x => string.Equals(x.Status, "Pending", StringComparison.OrdinalIgnoreCase)),
                CryCount = activeCrySummary.Total,
                ChildCryCounts = activeCrySummary.PerChild
            };
        }

        public void Dispose()
        {
            if (_ownsContext)
            {
                _db.Dispose();
            }
            if (_notificationService is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        private List<JobChildDTO> GetJobChildren(int jobId)
        {
            var rows = _db.Database.SqlQuery<JobChildDTO>(
                @"SELECT c.Child_ID, c.ChildName, c.DOB, c.Gender,
                         c.PictureAddress, c.SpecialRequirements
                  FROM JobChildren jc
                  INNER JOIN Child c ON c.Child_ID = jc.Child_ID
                  WHERE jc.Job_ID = @p0
                    AND jc.IsDeleted = 0
                    AND c.IsDeleted = 0
                  ORDER BY jc.JobChild_ID",
                jobId).ToList();

            foreach (var row in rows)
            {
                if (row.DOB.HasValue)
                {
                    var today = DateTime.Today;
                    int age = today.Year - row.DOB.Value.Year;
                    if (today < row.DOB.Value.AddYears(age)) age--;
                    row.ChildAge = age;
                }
            }

            return rows;
        }

        /// <summary>
        /// Phase 8D — every non-deleted day of a series, ordered by occurrence.
        ///
        /// /jobs/sitter/{id} only returns jobs ASSIGNED to that sitter, so a
        /// sibling that was cancelled or released back to Open was invisible to
        /// them — the sitter's pagination bar therefore showed fewer days than
        /// the parent's. Both screens now read this single source of truth.
        ///
        /// Returns null when the caller is not a participant: the owning parent,
        /// the assigned sitter, or a sitter who was invited to the series.
        /// Without that check any authenticated user could enumerate arbitrary
        /// series ids and read another family's schedule.
        /// </summary>
        public IEnumerable<SeriesSiblingDto> GetSeriesJobs(
            int seriesId, int currentUserId, string currentRole)
        {
            var seriesJobs = _db.Jobs
                .Where(j => j.JobSeries_ID == seriesId && !j.IsDeleted)
                .ToList();

            if (seriesJobs.Count == 0)
                return null;

            bool isParent = string.Equals(currentRole, "Parent",
                              StringComparison.OrdinalIgnoreCase)
                && seriesJobs.Any(j => GuardianAccessHelper.ParentCanAccessJob(_db, currentUserId, j));

            // Assigned sitter covers the normal case.
            bool isSitter = string.Equals(currentRole, "Sitter",
                              StringComparison.OrdinalIgnoreCase)
                && seriesJobs.Any(j => j.AssignedSitter_ID == currentUserId);

            // An invited-but-not-yet-hired sitter must see the series too,
            // otherwise the bar is empty on a pending series. JobInvitation is
            // not in the EDMX model, so this check is raw SQL (same pattern as
            // the decline-day frequency cap).
            if (!isParent && !isSitter
                && string.Equals(currentRole, "Sitter", StringComparison.OrdinalIgnoreCase))
            {
                var jobIds = seriesJobs.Select(j => j.Job_ID).ToList();
                isSitter = _db.Database
                    .SqlQuery<int>(
                        "SELECT COUNT(1) FROM JobInvitation " +
                        "WHERE Sitter_ID = @p0 AND Job_ID IN (" +
                        string.Join(",", jobIds) + ")",
                        currentUserId)
                    .FirstOrDefault() > 0;
            }

            if (!isParent && !isSitter)
                return null;

            return seriesJobs
                .OrderBy(j => j.SeriesOccurrenceIndex ?? 0)
                .ThenBy(j => j.JobDate)
                .Select(j => new SeriesSiblingDto
                {
                    Job_ID = j.Job_ID,
                    JobSeries_ID = j.JobSeries_ID,
                    SeriesOccurrenceIndex = j.SeriesOccurrenceIndex,
                    JobDate = j.JobDate,
                    Status = j.Status,
                    AssignedSitter_ID = j.AssignedSitter_ID,
                    Parent_ID = j.Parent_ID,
                    SessionStartedAt = j.SessionStartedAt,
                    SessionEndedAt = j.SessionEndedAt,
                    Payment = j.Payment
                })
                .ToList();
        }

        /// <summary>
        /// Returns the recurring-contract summary for the current job and all of
        /// its non-deleted siblings. Date-only weekdays are returned once each
        /// in Monday-through-Sunday order.
        /// </summary>
        private (int? Id, int? Index, int? Count, decimal? TotalPayment,
            DateTime? StartDate, DateTime? EndDate, string[] Days) GetSeriesSummary(
            int jobId, int? seriesId)
        {
            if (!seriesId.HasValue)
                return (null, null, null, null, null, null, new string[0]);

            var siblings = _db.Jobs
                .Where(j => j.JobSeries_ID == seriesId.Value && !j.IsDeleted)
                .Select(j => new { j.Job_ID, j.SeriesOccurrenceIndex, j.Payment, j.JobDate })
                .ToList();

            if (siblings.Count == 0)
                return (null, null, null, null, null, null, new string[0]);

            var own = siblings.FirstOrDefault(j => j.Job_ID == jobId);
            var datedSiblings = siblings
                .Select(j => j.JobDate)
                .ToList();
            var days = siblings
                .Select(j => ((int)j.JobDate.DayOfWeek + 6) % 7)
                .Distinct()
                .OrderBy(day => day)
                .Select(day => new[] { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" }[day])
                .ToArray();

            return (
                seriesId,
                own == null ? (int?)null : own.SeriesOccurrenceIndex,
                siblings.Count,
                siblings.Sum(j => j.Payment ?? 0m),
                datedSiblings.Count == 0 ? (DateTime?)null : datedSiblings.Min(),
                datedSiblings.Count == 0 ? (DateTime?)null : datedSiblings.Max(),
                days);
        }

        /// <summary>
        /// TerminateSeries: terminates the recurring series for the given job.
        /// </summary>
        public (string Message, int Count) TerminateSeries(
            int jobId, string scope, string currentRole, int currentUserId)
        {
            var anchor = _db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (anchor == null) throw new ArgumentException("Job not found.");
            if (!anchor.JobSeries_ID.HasValue)
                throw new InvalidOperationException("This job is not part of a series.");

            bool isParent = currentRole == UserRole.Parent.ToDisplayString()
                            && GuardianAccessHelper.ParentCanAccessJob(_db, currentUserId, anchor);
            bool isSitter = currentRole == UserRole.Sitter.ToDisplayString()
                            && anchor.AssignedSitter_ID == currentUserId;
            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException(
                    "Only the series parent or assigned sitter can terminate it.");

            string scopeNormalized = (scope ?? "future").Trim().ToLowerInvariant();
            DateTime today = DateTime.Today;

            var seriesJobs = _db.Jobs
                .Where(j => j.JobSeries_ID == anchor.JobSeries_ID.Value && !j.IsDeleted)
                .ToList();

            int affected = 0;
            // Phase 5/6: every day this termination cancels must also stop monitoring.
            var terminatedJobIds = new List<int>();
            // Phase 1B/G1: job updates + notifications commit atomically on THIS
            // context (notifications are raw SQL so they cannot commit separately).
            // The monitoring/cry hook below intentionally runs AFTER commit: it is
            // best-effort and idempotent (guarded UPDATEs on Active/Open rows), so
            // a hook failure can never undo a termination — and re-running it is safe.
            using (var tx = _db.Database.BeginTransaction())
            {
                foreach (var j in seriesJobs)
                {
                    bool inScope =
                        scopeNormalized == "all" ||
                        (scopeNormalized == "future" && j.JobDate >= today);
                    if (!inScope) continue;
                    if (string.Equals(j.Status, "Completed", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(j.Status, "Cancelled", StringComparison.OrdinalIgnoreCase)) continue;

                    int? previousSitter = j.AssignedSitter_ID;
                    j.Status = "Cancelled";
                    j.CancellationReason = $"Series terminated by {currentRole}";
                    j.CancelledAt = DateTime.UtcNow;
                    j.AssignedSitter_ID = null;
                    affected++;
                    terminatedJobIds.Add(j.Job_ID);

                    if (isParent && previousSitter.HasValue)
                    {
                        InsertNotification(previousSitter.Value, "Sitter",
                            "A series you were assigned to was terminated by the parent.",
                            "SeriesTerminatedByParent");
                    }
                    else if (isSitter && j.Parent_ID.HasValue)
                    {
                        InsertNotification(j.Parent_ID.Value, "Parent",
                            "Your series booking was terminated by the sitter.",
                            "SeriesTerminatedBySitter");
                    }
                }

                _db.SaveChanges();
                tx.Commit();
            }

            // Phase 5/6: every day this termination just cancelled is terminal for
            // monitoring too — end its Active session(s) and cancel unresolved cry
            // incidents (same rule as a single job cancellation).
            foreach (int terminatedJobId in terminatedJobIds)
                TryCancelMonitoringForTerminalJob(terminatedJobId, CryIncidentService.CancelJobCancelled, currentUserId, currentRole);

            return ($"Series terminated. {affected} bookings cancelled.", affected);
        }

        /// <summary>
        /// Phase 5/6 hook: the job is no longer In Progress (Cancelled/Completed),
        /// so monitoring must stop as well. Ends the Active MonitorSession(s) of the
        /// job and cancels its unresolved cry incidents with the given reason
        /// (JobCancelled / JobCompleted).
        ///
        /// BEST-EFFORT BY DESIGN: failures are traced instead of failing the status
        /// change the caller already performed. That is safe because the escalation
        /// sweep independently re-checks the job status before it notifies anybody —
        /// so even a hook that could not run can never produce a stale escalation.
        /// </summary>
        private void TryCancelMonitoringForTerminalJob(int jobId, string reason, int currentUserId, string currentRole)
        {
            try
            {
                CryIncidentService.CancelForJobNoLongerInProgress(_db, jobId, reason, currentUserId, currentRole);

                // Phase 7: a terminal job must also invalidate its pause/DND state,
                // so a Pending pause can never be approved and an Approved pause
                // can never keep suppressing a cry for a sitting that is over.
                // Uses the SAME session list the incident cancellation just ended.
                var sessionIds = _db.Database.SqlQuery<int>(
                    "SELECT MonitorSession_ID FROM MonitorSession WHERE Job_ID = @p0 AND IsDeleted = 0",
                    jobId).ToList();
                var guardians = new GuardianConnectionService(_db, ownsContext: false);
                foreach (int sessionId in sessionIds)
                {
                    guardians.InvalidateForTerminalSession(sessionId, currentUserId, currentRole);
                }
            }
            catch (Exception ex)
            {
                Trace.TraceError(
                    "JobService: could not stop monitoring for terminal job {0} ({1}): {2}", jobId, reason, ex);
            }
        }
        /// <summary>
        /// Read-only pre-write check for the recurring-booking table used by
        /// JobService.CreateJob. Returns true when the schema exists; false when
        /// the table is missing (e.g. a freshly restored schema). Never writes and
        /// never throws, so the caller can safely return a 503 readiness message
        /// instead of a raw SQL error.
        /// </summary>
        private CreateJobResult CreateJobsForSelectedOccurrences(
            CreateJobDto dto,
            Babysitter sitter,
            List<int> childIdsToBook,
            string tasksJson,
            List<TimeSlot> allSlots,
            int primaryChildId,
            string primaryChildName,
            string parentName)
        {
            var slotMap = allSlots.ToDictionary(s => s.Slot_ID, s => s);

            // Normalize and merge duplicate dates in SelectedOccurrences
            var groupedOccurrences = dto.SelectedOccurrences
                .Where(o => o != null && o.SlotIds != null && o.SlotIds.Count > 0)
                .GroupBy(o => o.Date.Date)
                .Select(g => new
                {
                    Date = g.Key,
                    SlotIds = g.SelectMany(x => x.SlotIds).Distinct().ToList()
                })
                .OrderBy(o => o.Date)
                .ToList();

            if (groupedOccurrences.Count == 0)
                throw new ArgumentException("Select at least one available date and time period.");

            foreach (var occ in groupedOccurrences)
            {
                if (occ.SlotIds.Any(id => !slotMap.ContainsKey(id)))
                    throw new InvalidOperationException("Selection contains an invalid or retired time slot.");
            }

            bool isSeries = groupedOccurrences.Count > 1 ||
                            string.Equals(dto.AvailabilityType, "Repeat Days", StringComparison.OrdinalIgnoreCase);

            DateTime seriesStart = groupedOccurrences.First().Date;
            DateTime seriesEnd = groupedOccurrences.Last().Date;

            if (isSeries)
            {
                if (!string.IsNullOrWhiteSpace(dto.EndDate))
                {
                    DateTime parsedEnd;
                    if (!DateTime.TryParseExact(dto.EndDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsedEnd))
                        throw new ArgumentException("End date is not a valid date (expected YYYY-MM-DD).");
                    if (parsedEnd.Date < seriesStart)
                        throw new ArgumentException("End date must be on or after start date.");
                    seriesEnd = parsedEnd.Date;
                }

                int spanDays = (int)(seriesEnd - seriesStart).TotalDays;
                if (spanDays >= 1825)
                    throw new InvalidOperationException(
                        $"Series span cannot exceed 1,825 calendar days (5 years). Requested span is {spanDays} days.");

                int ceiling = ReadMaxSeriesOccurrences();
                if (groupedOccurrences.Count > ceiling)
                    throw new InvalidOperationException(
                        $"This schedule would create {groupedOccurrences.Count} bookings (limit {ceiling}).");

                if (!JobSeriesTableExists())
                {
                    return new CreateJobResult
                    {
                        Success = false,
                        Message = "Recurring bookings are temporarily unavailable. Please book a single day instead.",
                        PreferSingleDay = true
                    };
                }

                if (!string.IsNullOrWhiteSpace(dto.ClientRequestId))
                {
                    var pre = _seriesRepo.FindByClientRequestId(dto.ClientRequestId);
                    if (pre != null)
                    {
                        if (pre.ParentId != dto.ParentId)
                            throw new InvalidOperationException("Request id conflict. Retry with a new request id.");
                        return new CreateJobResult
                        {
                            Success = true,
                            Message = $"Duplicate request; returning original series ({pre.OccurrenceCount} bookings).",
                            JobId = pre.HeadJobId,
                            JobSeries_ID = pre.JobSeries_ID,
                            SeriesCount = pre.OccurrenceCount,
                            IdempotentReplay = true
                        };
                    }
                }
            }

            string titleBase = childIdsToBook.Count == 1
                ? $"Care needed for {primaryChildName} in {dto.City ?? "your city"}"
                : $"Care needed for {childIdsToBook.Count} children in {dto.City ?? "your city"}";
            string jobDescription = childIdsToBook.Count > 1
                ? $"Babysitting required for {childIdsToBook.Count} children"
                : "Babysitting required";

            int headJobId = 0;

            try
            {
                using (var tx = _db.Database.BeginTransaction())
                {
                    int lockResult = AcquireSitterBookingLock(sitter.Sitter_ID);
                    if (lockResult < 0)
                        throw new InvalidOperationException("Unable to acquire booking lock due to concurrent activity. Please try again.");

                    // Revalidate every selected occurrence (slot-level availability + no confirmed booking conflict)
                    bool hasGeoOccurrences = HasValidGeoCoordinates(dto.Latitude, dto.Longitude);
                    if (hasGeoOccurrences)
                    {
                        ValidateBookingGeoRadius(sitter, dto.Latitude.Value, dto.Longitude.Value);
                    }
                    string occCityFilter = hasGeoOccurrences ? null : dto.City;

                    foreach (var occ in groupedOccurrences)
                    {
                        var occSlots = occ.SlotIds.Select(id => slotMap[id]).ToList();
                        var minStart = occSlots.Min(s => s.StartTime.Value);
                        var maxEnd = occSlots.Max(s => s.EndTime.Value);
                        _consistency.ValidateSingleDayAvailability(
                            sitter.Sitter_ID, occ.Date, minStart, maxEnd, occ.SlotIds, occCityFilter);
                    }

                    int totalOcc = groupedOccurrences.Count;
                    for (int idx = 0; idx < totalOcc; idx++)
                    {
                        var occ = groupedOccurrences[idx];
                        decimal occRate = ResolveRateForDate(sitter, occ.Date);
                        double occHours = occ.SlotIds.Sum(id => (slotMap[id].EndTime.Value - slotMap[id].StartTime.Value).TotalHours);
                        decimal occPayment = occRate * (decimal)occHours;

                        string occTitle = isSeries
                            ? $"{titleBase} (Series {idx + 1} of {totalOcc})"
                            : $"{titleBase} on {occ.Date:MMM dd}";

                        int jobId = _db.Database.SqlQuery<int>(
                            "INSERT INTO Job (Parent_ID, Child_ID, Title, Description, JobDate, Status, Payment, City, IsDeleted, JobSeries_ID, SeriesOccurrenceIndex, AssignedTasks) " +
                            "VALUES (@p0, @p1, @p2, @p3, @p4, N'Open', @p5, @p6, 0, @p7, @p8, @p9); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            new SqlParameter("@p0", SqlDbType.Int) { Value = dto.ParentId },
                            new SqlParameter("@p1", SqlDbType.Int) { Value = primaryChildId },
                            new SqlParameter("@p2", SqlDbType.NVarChar, 200) { Value = occTitle },
                            new SqlParameter("@p3", SqlDbType.NVarChar) { Value = jobDescription },
                            new SqlParameter("@p4", SqlDbType.Date) { Value = occ.Date },
                            new SqlParameter("@p5", SqlDbType.Decimal) { Value = occPayment },
                            new SqlParameter("@p6", SqlDbType.NVarChar, 100) { Value = dto.City ?? "" },
                            new SqlParameter("@p7", SqlDbType.Int) { Value = (idx == 0 || !isSeries) ? (object)DBNull.Value : headJobId },
                            new SqlParameter("@p8", SqlDbType.Int) { Value = idx + 1 },
                            new SqlParameter("@p9", SqlDbType.NVarChar) { Value = (object)tasksJson ?? DBNull.Value })
                            .First();

                        if (idx == 0)
                        {
                            headJobId = jobId;
                            if (isSeries)
                            {
                                var firstOccSlots = occ.SlotIds.Select(id => slotMap[id]).ToList();
                                var wantedDays = groupedOccurrences
                                    .Select(o => o.Date.DayOfWeek)
                                    .Distinct()
                                    .OrderBy(d => d)
                                    .ToList();
                                string maskDisplay = string.Join(",", wantedDays.Select(d => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(d)));
                                _seriesRepo.Insert(headJobId, seriesStart, seriesEnd, maskDisplay,
                                    firstOccSlots.Min(s => s.StartTime.Value),
                                    firstOccSlots.Max(s => s.EndTime.Value),
                                    "Active", dto.ClientRequestId);
                                _db.Database.ExecuteSqlCommand(
                                    "UPDATE Job SET JobSeries_ID = @p0 WHERE Job_ID = @p1",
                                    headJobId, headJobId);
                            }
                        }

                        if (dto.Latitude.HasValue && dto.Longitude.HasValue)
                        {
                            _db.Database.ExecuteSqlCommand(
                                "UPDATE Job SET Latitude = @p0, Longitude = @p1 WHERE Job_ID = @p2",
                                dto.Latitude.Value, dto.Longitude.Value, jobId);
                        }

                        foreach (var childId in childIdsToBook.Distinct())
                        {
                            _db.Database.ExecuteSqlCommand(
                                "INSERT INTO JobChildren (Job_ID, Child_ID, IsDeleted) VALUES (@p0, @p1, 0)",
                                jobId, childId);
                        }

                        foreach (var slotId in occ.SlotIds)
                        {
                            _db.Database.ExecuteSqlCommand(
                                "INSERT INTO JobTimeSlot (Job_ID, Slot_ID) VALUES (@p0, @p1)",
                                jobId, slotId);
                        }

                        _db.Database.ExecuteSqlCommand(
                            "INSERT INTO JobInvitation (Job_ID, Sitter_ID, Status, InvitedAt) VALUES (@p0, @p1, N'Invited', SYSUTCDATETIME())",
                            jobId, dto.SitterId);
                    }

                    string notifMsg = isSeries
                        ? $"{parentName} invited you to a {totalOcc}-day booking request: {titleBase}"
                        : $"{parentName} invited you to a job: {titleBase} on {seriesStart:MMM dd}";

                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO Notification (UserID, UserRole, Message, IsRead, CreatedAt, Type, IsDeleted, Job_ID) " +
                        "VALUES (@p0, N'Sitter', @p1, 0, GETDATE(), N'InvitationReceived', 0, @p2)",
                        dto.SitterId, notifMsg, headJobId);

                    tx.Commit();
                }
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                if (string.IsNullOrWhiteSpace(dto.ClientRequestId)) throw;
                using (var fresh = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var existing = new JobSeriesRepository(fresh).FindByClientRequestId(dto.ClientRequestId);
                    if (existing == null || existing.ParentId != dto.ParentId)
                        throw new InvalidOperationException("Request id conflict. Retry with a new request id.");
                    return new CreateJobResult
                    {
                        Success = true,
                        Message = $"Duplicate request; returning original series ({existing.OccurrenceCount} bookings).",
                        JobId = existing.HeadJobId,
                        JobSeries_ID = existing.JobSeries_ID,
                        SeriesCount = existing.OccurrenceCount,
                        IdempotentReplay = true
                    };
                }
            }

            return new CreateJobResult
            {
                Success = true,
                Message = isSeries
                    ? $"Request created for {groupedOccurrences.Count} selected occurrence(s)."
                    : "Job created successfully. The sitter can now accept it.",
                JobId = headJobId,
                JobSeries_ID = isSeries ? (int?)headJobId : null,
                SeriesCount = groupedOccurrences.Count
            };
        }

        public (string Message, int CancelledCount) CancelSelectedPendingJobs(CancelSelectedJobsDto dto, int currentParentId)
        {
            if (dto == null || dto.JobIds == null || dto.JobIds.Count == 0)
                throw new ArgumentException("Select at least one pending request to cancel.");
            if (currentParentId <= 0)
                throw new UnauthorizedAccessException("Not authenticated.");

            var distinctIds = dto.JobIds.Where(id => id > 0).Distinct().ToList();
            if (distinctIds.Count == 0)
                throw new ArgumentException("Select at least one valid request ID.");

            string reason = string.IsNullOrWhiteSpace(dto.Reason)
                ? "Cancelled by parent before acceptance"
                : dto.Reason.Trim();

            using (var tx = _db.Database.BeginTransaction())
            {
                var jobs = _db.Jobs
                    .Where(j => distinctIds.Contains(j.Job_ID) && !j.IsDeleted)
                    .ToList();

                if (jobs.Count != distinctIds.Count)
                    throw new InvalidOperationException("One or more selected requests could not be found.");

                foreach (var job in jobs)
                {
                    if (!GuardianAccessHelper.ParentCanAccessJob(_db, currentParentId, job))
                        throw new UnauthorizedAccessException("You can only cancel your own pending requests.");

                    if (!string.Equals(job.Status, JobStatus.Open.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                        || job.AssignedSitter_ID.HasValue)
                    {
                        throw new InvalidOperationException(
                            $"Booking on {job.JobDate:yyyy-MM-dd} is already {job.Status} and cannot be cancelled as a pending request.");
                    }

                    int acceptedCount = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(1) FROM JobInvitation WHERE Job_ID = @p0 AND Status IN ('Accepted', 'Hired')",
                        job.Job_ID).FirstOrDefault();
                    if (acceptedCount > 0)
                    {
                        throw new InvalidOperationException(
                            $"Request on {job.JobDate:yyyy-MM-dd} has already been accepted by a sitter and cannot be cancelled through pending-request cancellation.");
                    }
                }

                string idCsv = string.Join(",", distinctIds);
                _db.Database.ExecuteSqlCommand(
                    "UPDATE Job SET Status = 'Cancelled', CancelledAt = GETUTCDATE(), CancellationReason = @p0 " +
                    "WHERE Job_ID IN (" + idCsv + ") AND Status = 'Open' AND IsDeleted = 0",
                    new SqlParameter("@p0", SqlDbType.NVarChar, 500) { Value = reason });

                _db.Database.ExecuteSqlCommand(
                    "UPDATE JobInvitation SET Status = 'Cancelled', RespondedAt = SYSUTCDATETIME() " +
                    "WHERE Job_ID IN (" + idCsv + ") AND Status = 'Invited'");

                tx.Commit();
            }

            return ($"Cancelled {distinctIds.Count} selected pending request(s).", distinctIds.Count);
        }

        public bool CanParentAccessJob(int jobId, int parentId)
        {
            return GuardianAccessHelper.ParentCanAccessJobId(_db, parentId, jobId);
        }

        public List<JobExtensionRequestDto> GetJobExtensions(int jobId, int currentUserId, string currentRole)
        {
            return JobExtensionHelper.GetExtensionsForJob(_db, jobId, currentUserId, currentRole);
        }

        private sealed class CryAlertRow
        {
            public int? Child_ID { get; set; }
            public int? MonitorSession_ID { get; set; }
            public DateTime CreatedAt { get; set; }
        }

        private static (int Total, List<ChildCryCountDto> PerChild) ComputeJobCrySummary(
            BabySitterBooking_and_BabyMinderEntities db,
            Job job,
            List<JobChildDTO> jobChildren)
        {
            var perChild = new List<ChildCryCountDto>();
            if (db == null || job == null)
                return (0, perChild);

            var childList = jobChildren ?? new List<JobChildDTO>();
            var allowedChildIds = new HashSet<int>(childList.Select(c => c.Child_ID));
            if (job.Child_ID.HasValue && job.Child_ID.Value > 0)
                allowedChildIds.Add(job.Child_ID.Value);

            var validSessionIds = new HashSet<int>(
                db.Database.SqlQuery<int>(
                    "SELECT MonitorSession_ID FROM dbo.MonitorSession WHERE Job_ID = @p0 AND IsDeleted = 0",
                    job.Job_ID).ToList());

            var alerts = db.Database.SqlQuery<CryAlertRow>(
                "SELECT Child_ID, MonitorSession_ID, CreatedAt FROM dbo.CryAlert WHERE JobId = @p0 AND IsDeleted = 0",
                job.Job_ID).ToList();

            var filtered = alerts.Where(a =>
            {
                if (a.Child_ID.HasValue && allowedChildIds.Count > 0 && !allowedChildIds.Contains(a.Child_ID.Value))
                    return false;

                if (a.MonitorSession_ID.HasValue)
                {
                    if (!validSessionIds.Contains(a.MonitorSession_ID.Value))
                        return false;
                }
                else
                {
                    if (job.SessionStartedAt.HasValue && a.CreatedAt < job.SessionStartedAt.Value)
                        return false;
                    if (job.SessionEndedAt.HasValue && a.CreatedAt > job.SessionEndedAt.Value)
                        return false;
                }

                return true;
            }).ToList();

            foreach (var c in childList)
            {
                perChild.Add(new ChildCryCountDto
                {
                    ChildId = c.Child_ID,
                    ChildName = c.ChildName,
                    CryCount = filtered.Count(a => a.Child_ID == c.Child_ID)
                });
            }

            return (filtered.Count, perChild);
        }

        public JobExtensionRequestDto RequestJobExtension(int jobId, int additionalMinutes, int currentUserId, string currentRole)
        {
            return JobExtensionHelper.RequestExtension(_db, _notificationService, jobId, additionalMinutes, currentUserId, currentRole);
        }

        public JobExtensionRequestDto AcceptJobExtension(int jobId, int extensionId, int currentUserId, string currentRole)
        {
            return JobExtensionHelper.AcceptExtension(_db, _notificationService, jobId, extensionId, currentUserId, currentRole);
        }

        public JobExtensionRequestDto RejectJobExtension(int jobId, int extensionId, string reason, int currentUserId, string currentRole)
        {
            return JobExtensionHelper.RejectExtension(_db, _notificationService, jobId, extensionId, reason, currentUserId, currentRole);
        }

        public JobDetailsResultDto GetJobTasksForParticipant(int jobId, int currentUserId, string currentRole)
        {
            return JobTaskCompletionHelper.GetJobTasksForParticipant(_db, this, jobId, currentUserId, currentRole);
        }

        public JobTaskCompletionDto CompleteJobTask(int jobId, int childId, string taskId, int currentSitterId, string currentRole)
        {
            return JobTaskCompletionHelper.CompleteTask(_db, jobId, childId, taskId, currentSitterId, currentRole);
        }

        private static bool JobSeriesTableExists()
        {
            const string sql = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'JobSeries'";
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                int count = db.Database.SqlQuery<int>(sql).FirstOrDefault();
                return count > 0;
            }
        }

    }



}



