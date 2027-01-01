using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using WebApplication2.DTOs;
using WebApplication2.Enums;
using WebApplication2.Infrastructure;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class MatchingService : IMatchingService, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        private readonly bool _featureEnabled;
        private readonly IAvailabilityEvaluator _evaluator;

        public MatchingService() : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true, featureEnabledOverride: null)
        {
        }

        public MatchingService(BabySitterBooking_and_BabyMinderEntities db, bool ownsContext = false, bool? featureEnabledOverride = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
            _featureEnabled = featureEnabledOverride ?? ReadFeatureFlag();
            _evaluator = new AvailabilityEvaluator(_db, ownsContext: false, featureEnabledOverride: _featureEnabled);
        }

        private static bool ReadFeatureFlag()
        {
            return string.Equals(ConfigurationManager.AppSettings["EnableRecurringRules"],
                                  "true", StringComparison.OrdinalIgnoreCase);
        }

        public IEnumerable<MatchingSitterResultDto> GetMatchingSitters(int jobId, int currentUserId)
        {
            var job = _db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");

            if (!GuardianAccessHelper.ParentCanAccessJob(_db, currentUserId, job))
                throw new UnauthorizedAccessException("You are not allowed to access this job.");

            string jobCity = (job.City ?? "").Trim().ToLower();

            var jobSlotIds = _db.JobTimeSlots
                .Where(js => js.Job_ID == jobId && js.Slot_ID.HasValue)
                .Select(js => js.Slot_ID.Value)
                .ToList();

            // Pre-computed constants for EF6 translation
            string sitterRole = UserRole.Sitter.ToDisplayString();

            // 1. Concrete availability matching sitters
            var concreteSitters = (
                from b in _db.Babysitters
                join sa in _db.SitterAvailabilities on b.Sitter_ID equals sa.Sitter_ID
                where !b.IsDeleted
                   && !sa.IsDeleted
                   && sa.AvailableDate == job.JobDate
                   && sa.Slot_ID.HasValue && jobSlotIds.Contains(sa.Slot_ID.Value)
                   && sa.City.Trim().ToLower() == jobCity
                select b
            ).Distinct().ToList();

            var matchedSitters = new List<Babysitter>(concreteSitters);

            // 2. Recurring availability matching sitters (when feature flag enabled)
            if (_featureEnabled)
            {
                var allTimeSlots = _db.TimeSlots.Where(ts => !ts.IsDeleted).ToList();
                var requiredJobSlots = allTimeSlots.Where(ts => jobSlotIds.Contains(ts.Slot_ID)).ToList();

                int dayOfWeek = (int)job.JobDate.DayOfWeek;
                DateTime jobDateOnly = job.JobDate.Date;

                var alreadyMatchedIds = new HashSet<int>(matchedSitters.Select(s => s.Sitter_ID));
                var otherSitters = _db.Babysitters.Where(b => !b.IsDeleted && !alreadyMatchedIds.Contains(b.Sitter_ID)).ToList();
                var otherSitterIds = otherSitters.Select(b => b.Sitter_ID).ToList();

                if (otherSitterIds.Count > 0)
                {
                    var rules = GetActiveRecurringRules(otherSitterIds, jobDateOnly, jobDateOnly);
                    var rulesOnDate = rules.Where(r =>
                        r.Weekday == dayOfWeek &&
                        r.EffectiveStart.Date <= jobDateOnly &&
                        r.EffectiveEnd.Date >= jobDateOnly &&
                        (string.IsNullOrEmpty(jobCity) || r.City == null || r.City.Trim().ToLower() == jobCity)
                    ).ToList();

                    foreach (var s in otherSitters)
                    {
                        var sRules = rulesOnDate.Where(r => r.SitterId == s.Sitter_ID).ToList();
                        if (sRules.Count == 0) continue;

                        bool coversAllSlots = requiredJobSlots.All(slot =>
                            slot.StartTime.HasValue && slot.EndTime.HasValue &&
                            sRules.Any(r => r.StartTime <= slot.StartTime.Value && r.EndTime >= slot.EndTime.Value));

                        if (coversAllSlots && !HasConflictingJobs(s.Sitter_ID, jobDateOnly, jobSlotIds, requireCommuteBuffer: false))
                        {
                            matchedSitters.Add(s);
                        }
                    }
                }
            }

            // Rule G: exclude locked sitters from matches
            var candidateIds = matchedSitters.Select(s => s.Sitter_ID).ToList();
            if (candidateIds.Any())
            {
                var idList = string.Join(",", candidateIds);
                var lockedRows = _db.Database
                    .SqlQuery<SitterLockoutRow>(
                        "SELECT Sitter_ID, SitterLockedUntil FROM Babysitter WHERE Sitter_ID IN (" + idList + ")")
                    .ToList();

                var lockedNow = new HashSet<int>(lockedRows
                    .Where(r => r.SitterLockedUntil.HasValue && r.SitterLockedUntil.Value > DateTime.UtcNow)
                    .Select(r => r.Sitter_ID));

                if (lockedNow.Any())
                    matchedSitters = matchedSitters.Where(s => !lockedNow.Contains(s.Sitter_ID)).ToList();
            }

            // Workstream B: exclude globally paused sitters
            matchedSitters = matchedSitters
                .Where(s => !SitterEligibilityHelper.IsSitterPaused(s.AvailabilityStatus))
                .ToList();

            // Phase 5D (G5/G6): exclude sitters marked off on job.JobDate
            var remainingIds = matchedSitters.Select(s => s.Sitter_ID).ToList();
            if (remainingIds.Any())
            {
                var jobDateOnly = job.JobDate.Date;
                var daysOffOnDate = SitterDayOffHelper.GetDaysOffMap(_db, remainingIds, jobDateOnly, jobDateOnly);
                if (daysOffOnDate.Count > 0)
                {
                    matchedSitters = matchedSitters
                        .Where(s => !daysOffOnDate.Contains((s.Sitter_ID, jobDateOnly)))
                        .ToList();
                }
            }

            // Phase 4A: exclude sitters blocked by this parent
            var blockedForJobParent = ParentSitterPreferenceHelper.GetBlockedSitterIds(_db, currentUserId);
            if (blockedForJobParent.Count > 0)
                matchedSitters = matchedSitters.Where(s => !blockedForJobParent.Contains(s.Sitter_ID)).ToList();

            var result = matchedSitters.Select(b => new MatchingSitterResultDto
            {
                Sitter_ID = b.Sitter_ID,
                FullName = b.FullName,
                HourlyRate = b.HourlyRate,
                ExperienceYears = b.ExperienceYears,
                PictureAddress = b.PictureAddress,
                Rating = _db.Reviews
                    .Where(r => !r.IsDeleted && r.ReviewFor_ID == b.Sitter_ID && r.ReviewForRole == sitterRole)
                    .Average(r => (decimal?)r.Rating) ?? 0
            }).GroupBy(r => r.Sitter_ID).Select(g => g.First()).ToList();

            return result;
        }

        public List<SitterDTO> FilterSitters(FilterSittersDTO filter)
        {
            if (filter == null)
                filter = new FilterSittersDTO();

            var query = _db.Babysitters.Where(s => !s.IsDeleted
                && (s.AvailabilityStatus == null || s.AvailabilityStatus.Trim().ToLower() != "paused"));

            if (filter.MinExperience.HasValue)
                query = query.Where(s => s.ExperienceYears >= filter.MinExperience);

            if (!string.IsNullOrEmpty(filter.City))
            {
                string city = filter.City.ToLower().Trim();
                if (_featureEnabled)
                {
                    var recurringSitterIdsInCity = _db.Database.SqlQuery<int>(
                        "SELECT DISTINCT Sitter_ID FROM SitterRecurringRule " +
                        "WHERE IsDeleted = 0 AND IsActive = 1 AND LOWER(LTRIM(RTRIM(City))) = @pCity",
                        new SqlParameter("@pCity", SqlDbType.NVarChar) { Value = city }).ToList();

                    query = query.Where(s => recurringSitterIdsInCity.Contains(s.Sitter_ID) ||
                                             _db.SitterAvailabilities.Any(sa => !sa.IsDeleted && sa.Sitter_ID == s.Sitter_ID &&
                                                                               sa.City.ToLower().Trim() == city));
                }
                else
                {
                    query = query.Where(s => _db.SitterAvailabilities
                        .Any(sa => !sa.IsDeleted && sa.Sitter_ID == s.Sitter_ID &&
                                   sa.City.ToLower().Trim() == city));
                }
            }

            // Pre-computed constants for EF6 translation
            string sitterRole = UserRole.Sitter.ToDisplayString();

            var rawSitters = query.ToList();
            var genders = SitterEligibilityHelper.GetSitterGenders(_db, rawSitters.Select(x => x.Sitter_ID));
            var nowUtc = DateTime.UtcNow;

            var sitters = rawSitters.Select(s => new SitterDTO
            {
                Sitter_ID = s.Sitter_ID,
                FullName = s.FullName,
                HourlyRate = s.HourlyRate ?? 0,
                ExperienceYears = s.ExperienceYears ?? 0,
                PictureAddress = s.PictureAddress,
                DOB = s.DOB,
                Age = SitterEligibilityHelper.ComputeAge(s.DOB, nowUtc),
                Gender = genders.ContainsKey(s.Sitter_ID) ? genders[s.Sitter_ID] : null,
                AvailabilityStatus = string.IsNullOrWhiteSpace(s.AvailabilityStatus) ? SitterEligibilityHelper.StatusAvailable : s.AvailabilityStatus,
                City = filter.City,
                Rating = _db.Reviews
                    .Where(r => !r.IsDeleted && r.ReviewFor_ID == s.Sitter_ID && r.ReviewForRole == sitterRole)
                    .Average(r => (decimal?)r.Rating) ?? 0
            }).ToList();

            if (filter.MinRating.HasValue)
                sitters = sitters.Where(s => s.Rating >= filter.MinRating).ToList();

            if (filter.MinAge.HasValue || filter.MaxAge.HasValue || !string.IsNullOrWhiteSpace(filter.PreferredGender))
            {
                sitters = sitters.Where(s => SitterEligibilityHelper.MatchesEligibility(
                    s.DOB ?? default(DateTime), s.Gender, filter.MinAge, filter.MaxAge, filter.PreferredGender, out _)).ToList();
            }

            if (string.Equals(ClaimsPrincipalHelper.GetRole(), UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                int callerParentId = ClaimsPrincipalHelper.GetUserId();
                var blockedIds = ParentSitterPreferenceHelper.GetBlockedSitterIds(_db, callerParentId);
                if (blockedIds.Count > 0)
                    sitters = sitters.Where(s => !blockedIds.Contains(s.Sitter_ID)).ToList();
            }

            return sitters;
        }

        public List<SitterDTO> SearchSitters(SearchSittersDTO dto)
        {
            if (dto == null)
                throw new ArgumentNullException(nameof(dto));

            TimeSpan startTimeParsed = TimeSpan.Zero;
            TimeSpan endTimeParsed = TimeSpan.Zero;
            bool hasRequestedSlots = dto.RequestedSlotIds != null && dto.RequestedSlotIds.Any();
            if (!hasRequestedSlots)
            {
                if (string.IsNullOrWhiteSpace(dto.StartTime) || !TimeSpan.TryParse(dto.StartTime.Trim(), out startTimeParsed))
                    throw new ArgumentException("StartTime is required when RequestedSlotIds is not provided.");
                if (string.IsNullOrWhiteSpace(dto.EndTime) || !TimeSpan.TryParse(dto.EndTime.Trim(), out endTimeParsed))
                    throw new ArgumentException("EndTime is required when RequestedSlotIds is not provided.");
            }

            DateTime startDate = DateTime.Today;
            DateTime endDate = DateTime.Today;
            bool hasSelectedDates = dto.SelectedDates != null && dto.SelectedDates.Any();
            if (!string.IsNullOrWhiteSpace(dto.StartDate))
                DateTime.TryParse(dto.StartDate, out startDate);
            if (!string.IsNullOrWhiteSpace(dto.EndDate))
                DateTime.TryParse(dto.EndDate, out endDate);
            else if (!hasSelectedDates)
                endDate = startDate;

            var query = _db.Babysitters.Where(s => !s.IsDeleted
                && (s.AvailabilityStatus == null || s.AvailabilityStatus.Trim().ToLower() != "paused"));

            if (dto.MinExperienceYears.HasValue)
                query = query.Where(s => s.ExperienceYears >= dto.MinExperienceYears);

            bool hasGeo = dto.Latitude.HasValue && dto.Longitude.HasValue;

            if (!hasGeo && !string.IsNullOrEmpty(dto.City))
            {
                string cityLower = dto.City.ToLower().Trim();
                if (_featureEnabled)
                {
                    var recSitterIds = _db.Database.SqlQuery<int>(
                        "SELECT DISTINCT Sitter_ID FROM SitterRecurringRule " +
                        "WHERE IsDeleted = 0 AND IsActive = 1 AND (" +
                        "  LOWER(LTRIM(RTRIM(City))) = @pCity " +
                        "  OR LOWER(LTRIM(RTRIM(City))) LIKE '%' + @pCity + '%' " +
                        "  OR @pCity LIKE '%' + LOWER(LTRIM(RTRIM(City))) + '%' " +
                        ")",
                        new SqlParameter("@pCity", SqlDbType.NVarChar) { Value = cityLower }).ToList();

                    query = query.Where(s => recSitterIds.Contains(s.Sitter_ID) ||
                                             _db.SitterAvailabilities.Any(sa => !sa.IsDeleted && sa.Sitter_ID == s.Sitter_ID &&
                                                                               (sa.City.ToLower().Trim() == cityLower ||
                                                                                sa.City.ToLower().Contains(cityLower) ||
                                                                                cityLower.Contains(sa.City.ToLower()))));
                }
                else
                {
                    query = query.Where(s => _db.SitterAvailabilities
                        .Any(sa => !sa.IsDeleted && sa.Sitter_ID == s.Sitter_ID &&
                                   (sa.City.ToLower().Trim() == cityLower ||
                                    sa.City.ToLower().Contains(cityLower) ||
                                    cityLower.Contains(sa.City.ToLower()))));
                }
            }

            // Pre-computed constants for EF6 translation
            string sitterRole = UserRole.Sitter.ToDisplayString();

            var rawSearchSitters = query.ToList();
            var searchGenders = SitterEligibilityHelper.GetSitterGenders(_db, rawSearchSitters.Select(x => x.Sitter_ID));
            var searchChildPrefs = ChildEligibilityHelper.GetSitterChildPreferencesMap(_db, rawSearchSitters.Select(x => x.Sitter_ID));
            var searchNowUtc = DateTime.UtcNow;

            var sitters = rawSearchSitters.Select(s =>
            {
                var cp = searchChildPrefs.ContainsKey(s.Sitter_ID) ? searchChildPrefs[s.Sitter_ID] : null;
                return new SitterDTO
                {
                    Sitter_ID = s.Sitter_ID,
                    FullName = s.FullName,
                    HourlyRate = ResolveRate(s, dto),
                    ExperienceYears = s.ExperienceYears ?? 0,
                    PictureAddress = s.PictureAddress,
                    DOB = s.DOB,
                    Age = SitterEligibilityHelper.ComputeAge(s.DOB, searchNowUtc),
                    Gender = searchGenders.ContainsKey(s.Sitter_ID) ? searchGenders[s.Sitter_ID] : null,
                    PreferredChildMinAgeYears = cp?.MinChildAgeYears,
                    PreferredChildMaxAgeYears = cp?.MaxChildAgeYears,
                    PreferredChildGender = cp?.PreferredChildGender,
                    AcceptsMultipleChildren = cp?.AcceptsMultipleChildren ?? false,
                    MaxChildrenPerBooking = cp?.MaxChildrenPerBooking,
                    AvailabilityStatus = string.IsNullOrWhiteSpace(s.AvailabilityStatus) ? SitterEligibilityHelper.StatusAvailable : s.AvailabilityStatus,
                    City = dto.City,
                    Rating = _db.Reviews
                        .Where(r => !r.IsDeleted && r.ReviewFor_ID == s.Sitter_ID && r.ReviewForRole == sitterRole)
                        .Average(r => (decimal?)r.Rating) ?? 0
                };
            }).Where(s => s.Rating >= dto.MinRating).ToList();

            if (dto.MinAge.HasValue || dto.MaxAge.HasValue || !string.IsNullOrWhiteSpace(dto.PreferredGender))
            {
                sitters = sitters.Where(s => SitterEligibilityHelper.MatchesEligibility(
                    s.DOB ?? default(DateTime), s.Gender, dto.MinAge, dto.MaxAge, dto.PreferredGender, out _)).ToList();
            }

            // Validate selected ChildIds (ownership, age, gender, and actual child count).
            // Never trust a client-provided ChildCount without validating the actual selected children.
            var selectedChildIds = dto.ChildIds != null
                ? dto.ChildIds.Where(cid => cid > 0).Distinct().ToList()
                : new List<int>();
            var selectedChildren = new List<Child>();
            int effectiveChildCount = 0;

            if (selectedChildIds.Count > 0)
            {
                if (!string.Equals(ClaimsPrincipalHelper.GetRole(), UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Only an authenticated parent can filter by selected children.");

                int callerParentId = ClaimsPrincipalHelper.GetUserId();
                if (callerParentId <= 0)
                    throw new UnauthorizedAccessException("Authentication is required to filter by selected children.");

                var accessibleIds = GuardianAccessHelper.GetBookingAuthorizedChildIds(_db, callerParentId);
                if (selectedChildIds.Any(cid => !accessibleIds.Contains(cid)))
                    throw new UnauthorizedAccessException("Access denied: one or more selected children do not belong to your account.");

                selectedChildren = _db.Children
                    .Where(c => !c.IsDeleted && selectedChildIds.Contains(c.Child_ID))
                    .ToList();

                if (selectedChildren.Count != selectedChildIds.Count)
                    throw new UnauthorizedAccessException("Access denied: one or more selected children are unavailable.");

                effectiveChildCount = selectedChildren.Count;

                DateTime serviceDateForElig = DateTime.Today;
                if (!string.IsNullOrWhiteSpace(dto.StartDate) && DateTime.TryParse(dto.StartDate, out DateTime parsedStartForElig))
                    serviceDateForElig = parsedStartForElig.Date;

                // Apply every sitter's child age & gender preferences to EVERY selected child.
                sitters = sitters.Where(s =>
                {
                    var cp = searchChildPrefs.ContainsKey(s.Sitter_ID) ? searchChildPrefs[s.Sitter_ID] : null;
                    return selectedChildren.All(ch => ChildEligibilityHelper.EvaluateChildForSitter(ch, cp, serviceDateForElig).IsEligible);
                }).ToList();
            }
            else if (dto.ChildCount.HasValue && dto.ChildCount.Value > 1)
            {
                effectiveChildCount = dto.ChildCount.Value;
            }

            // Multi-child capacity filtering:
            // - Multi-child sitters remain fully eligible for single-child searches (effectiveChildCount <= 1).
            // - When effectiveChildCount > 1, exclude sitters who do not accept multiple children or whose max capacity < effectiveChildCount.
            if (effectiveChildCount > 1)
            {
                sitters = sitters
                    .Where(s => s.AcceptsMultipleChildren && (s.MaxChildrenPerBooking ?? 1) >= effectiveChildCount)
                    .ToList();
            }

            if (string.Equals(ClaimsPrincipalHelper.GetRole(), UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                int callerParentId = ClaimsPrincipalHelper.GetUserId();
                var blockedIds = ParentSitterPreferenceHelper.GetBlockedSitterIds(_db, callerParentId);
                if (blockedIds.Count > 0)
                    sitters = sitters.Where(s => !blockedIds.Contains(s.Sitter_ID)).ToList();
            }

            // Rule G: exclude locked sitters from search
            var candidateIds = sitters.Select(s => s.Sitter_ID).ToList();
            if (candidateIds.Any())
            {
                var idList = string.Join(",", candidateIds);
                var lockedRows = _db.Database
                    .SqlQuery<SitterLockoutRow>(
                        "SELECT Sitter_ID, SitterLockedUntil FROM Babysitter WHERE Sitter_ID IN (" + idList + ")")
                    .ToList();

                var lockedNow = new HashSet<int>(lockedRows
                    .Where(r => r.SitterLockedUntil.HasValue && r.SitterLockedUntil.Value > DateTime.UtcNow)
                    .Select(r => r.Sitter_ID));

                if (lockedNow.Any())
                    sitters = sitters.Where(s => !lockedNow.Contains(s.Sitter_ID)).ToList();
            }

            if (!sitters.Any())
                return new List<SitterDTO>();

            // Exclude soft-deleted/retired slots
            var allTimeSlots = _db.TimeSlots
                .Where(ts => !ts.IsDeleted && ts.StartTime.HasValue && ts.EndTime.HasValue)
                .OrderBy(ts => ts.StartTime)
                .ToList();

            List<TimeSlot> requiredSlots;
            if (dto.RequestedSlotIds != null && dto.RequestedSlotIds.Any())
            {
                var requestedSet = new HashSet<int>(dto.RequestedSlotIds);
                requiredSlots = allTimeSlots.Where(ts => requestedSet.Contains(ts.Slot_ID)).ToList();
            }
            else
            {
                requiredSlots = allTimeSlots
                    .Where(ts => ts.StartTime.Value < endTimeParsed && ts.EndTime.Value > startTimeParsed)
                    .ToList();
            }

            var requiredSlotIds = requiredSlots.Select(ts => ts.Slot_ID).ToList();

            if (!requiredSlotIds.Any())
                return new List<SitterDTO>();

            var datesToCheck = new List<DateTime>();

            if (dto.SelectedDates != null && dto.SelectedDates.Any())
            {
                foreach (var rawDate in dto.SelectedDates)
                {
                    DateTime parsed;
                    if (DateTime.TryParse(rawDate, out parsed))
                        datesToCheck.Add(parsed.Date);
                }
                datesToCheck = datesToCheck.Distinct().OrderBy(d => d).ToList();
            }
            else
            {
                // Normalize selected weekday strings to DayOfWeek (language-independent).
                // Accepts full names ('Monday') or 3-letter abbreviations ('Mon'), case-insensitive.
                var normalizedSelectedDays = new HashSet<DayOfWeek>();
                if (dto.SelectedDays != null)
                {
                    foreach (var raw in dto.SelectedDays)
                    {
                        var t = raw.Trim();
                        if (string.Equals(t, "Sunday", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t, "Sun", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Sunday);
                        else if (string.Equals(t, "Monday", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, "Mon", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Monday);
                        else if (string.Equals(t, "Tuesday", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, "Tue", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Tuesday);
                        else if (string.Equals(t, "Wednesday", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, "Wed", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Wednesday);
                        else if (string.Equals(t, "Thursday", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, "Thu", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Thursday);
                        else if (string.Equals(t, "Friday", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, "Fri", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Friday);
                        else if (string.Equals(t, "Saturday", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(t, "Sat", StringComparison.OrdinalIgnoreCase))
                            normalizedSelectedDays.Add(DayOfWeek.Saturday);
                    }
                }

                if (string.Equals(dto.AvailabilityType, AvailabilityType.OneDay.ToDisplayString(), StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(dto.AvailabilityType, "OneDay", StringComparison.OrdinalIgnoreCase))
                {
                    datesToCheck.Add(startDate.Date);
                }
                else
                {
                    for (var date = startDate.Date; date <= endDate.Date; date = date.AddDays(1))
                    {
                        if (normalizedSelectedDays.Count > 0 && normalizedSelectedDays.Contains(date.DayOfWeek))
                        {
                            datesToCheck.Add(date);
                        }
                    }
                }
            }
            if (!datesToCheck.Any())
                return new List<SitterDTO>();

            // Pre-compute availability for all sitter/date combinations using batched queries.
            var sitterIdsForBulk = sitters.Select(s => s.Sitter_ID).ToArray();
            var bulkResults = _evaluator.GetEffectiveSlotsBulk(sitterIdsForBulk, datesToCheck.ToArray(), hasGeo ? null : dto.City);
            var bulkLookup = new Dictionary<(int SitterId, DateTime Date), EffectiveAvailabilityResult>();
            for (var si = 0; si < sitterIdsForBulk.Length; si++)
            {
                for (var di = 0; di < datesToCheck.Count; di++)
                {
                    var idx = si * datesToCheck.Count + di;
                    bulkLookup[(sitterIdsForBulk[si], datesToCheck[di])] = bulkResults[idx];
                }
            }

            // Batch-load confirmed/accepted bookings (NOT pending 'Invited' requests)
            // across all candidate sitters and requested dates/slots.
            var bookedSlotSet = LoadConfirmedBookedSlots(sitterIdsForBulk, datesToCheck, requiredSlotIds);

            var finalSitters = new List<SitterDTO>();
            foreach (var s in sitters)
            {
                var breakdown = new List<DateSlotAvailabilityDto>();
                int availableCount = 0;
                int bookedCount = 0;
                int unavailableCount = 0;
                var availableDates = new HashSet<DateTime>();

                foreach (var date in datesToCheck)
                {
                    var effective = bulkLookup[(s.Sitter_ID, date)];

                    foreach (var slot in requiredSlots)
                    {
                        string status;
                        if (!effective.EffectiveSlotIds.Contains(slot.Slot_ID))
                        {
                            status = "Not Available";
                            unavailableCount++;
                        }
                        else if (bookedSlotSet.Contains((s.Sitter_ID, date.Date, slot.Slot_ID)))
                        {
                            status = "Booked";
                            bookedCount++;
                        }
                        else
                        {
                            status = "Available";
                            availableCount++;
                            availableDates.Add(date.Date);
                        }

                        breakdown.Add(new DateSlotAvailabilityDto
                        {
                            Date = date.ToString("yyyy-MM-dd"),
                            SlotId = slot.Slot_ID,
                            StartTime = slot.StartTime.Value.ToString(@"hh\:mm"),
                            EndTime = slot.EndTime.Value.ToString(@"hh\:mm"),
                            Label = $"{slot.StartTime.Value:hh\\:mm}–{slot.EndTime.Value:hh\\:mm}",
                            Status = status
                        });
                    }
                }

                int totalRequested = datesToCheck.Count * requiredSlots.Count;
                bool isRepeatDays = string.Equals(dto.AvailabilityType, "Repeat Days", StringComparison.OrdinalIgnoreCase);

                // Strict Repeat Days matching (approved product contract):
                // Every requested (date, period) occurrence MUST be Available.
                // Any active day off, existing booking conflict, or unavailable weekday/time excludes the sitter.
                // One Day retains its existing behaviour.
                if (isRepeatDays ? availableCount != totalRequested : availableCount == 0)
                {
                    Trace.TraceWarning(
                        "[MatchingSearch] Sitter {0} excluded ({1}): {2}/{3} available periods across {4} date(s) and {5} slot(s) (booked={6}, unavailable={7}).",
                        s.Sitter_ID,
                        isRepeatDays ? "strict Repeat Days" : "One Day",
                        availableCount, totalRequested, datesToCheck.Count, requiredSlots.Count, bookedCount, unavailableCount);
                    continue;
                }
                s.IsCommitted = false;
                s.AvailableCount = availableCount;
                s.BookedCount = bookedCount;
                s.UnavailableCount = unavailableCount;
                s.TotalRequestedCount = totalRequested;
                s.AvailableDateCount = availableDates.Count;
                s.TotalRequestedDateCount = datesToCheck.Count;
                s.AvailabilitySummary = bookedCount > 0
                    ? $"{availableDates.Count} of {datesToCheck.Count} day(s) · {availableCount} of {totalRequested} period(s) available ({bookedCount} booked)"
                    : $"{availableDates.Count} of {datesToCheck.Count} day(s) · {availableCount} of {totalRequested} period(s) available";
                s.AvailabilityBreakdown = breakdown;
                finalSitters.Add(s);
            }

            // ─── Geo-matching radius filter (raw SQL — coordinates live outside the EDMX) ─────
            // Rules (documented in GEO_MATCHING_REPORT.md):
            //  1. Sitter with no availability rows / no geo data        -> kept, DistanceKm = null
            //  2. Sitter with rows but none carrying coordinates        -> kept, DistanceKm = null
            //  3. Sitter with coords: kept only if at least ONE row's
            //     radius circle contains the parent point. DistanceKm   = shortest matching distance.
            //  4. Sitter with coords but ALL rows having RadiusKm null  -> kept, DistanceKm = null
            if (dto.Latitude.HasValue && dto.Longitude.HasValue && finalSitters.Any())
            {
                var sitterIds = finalSitters.Select(s => s.Sitter_ID).ToList();
                var idList = string.Join(",", sitterIds);
                var cityEscaped = (dto.City ?? "").Replace("'", "''").Trim().ToLower();

                var workAreaMap = SitterWorkAreaHelper.GetWorkAreaMap(_db, finalSitters.Select(s => s.Sitter_ID));

                var sql = "SELECT Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm FROM SitterAvailability " +
                          "WHERE IsDeleted = 0 AND Sitter_ID IN (" + idList + ")";

                if (!hasGeo)
                {
                    sql += " AND LOWER(LTRIM(RTRIM(City))) = '" + cityEscaped + "'";
                }

                var geoRows = _db.Database.SqlQuery<SitterAvailabilityCoordsDto>(sql).ToList();

                // Also include coordinates from active recurring rules when enabled
                if (_featureEnabled)
                {
                    var recGeoSql = "SELECT Rule_ID AS Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm " +
                                    "FROM SitterRecurringRule " +
                                    "WHERE IsDeleted = 0 AND IsActive = 1 AND Sitter_ID IN (" + idList + ")";
                    if (!hasGeo)
                    {
                        recGeoSql += " AND LOWER(LTRIM(RTRIM(City))) = '" + cityEscaped + "'";
                    }
                    var recGeoRows = _db.Database.SqlQuery<SitterAvailabilityCoordsDto>(recGeoSql).ToList();
                    geoRows.AddRange(recGeoRows);
                }

                // Also include coordinates from non-deleted one-time custom-date intervals
                bool hasCustomDateTable = _db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN OBJECT_ID(N'dbo.SitterCustomDateInterval', N'U') IS NOT NULL THEN 1 ELSE 0 END")
                    .FirstOrDefault() == 1;
                if (hasCustomDateTable)
                {
                    var customGeoSql = "SELECT Interval_ID AS Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm " +
                                       "FROM dbo.SitterCustomDateInterval " +
                                       "WHERE IsDeleted = 0 AND Sitter_ID IN (" + idList + ")";
                    if (!hasGeo)
                    {
                        customGeoSql += " AND LOWER(LTRIM(RTRIM(City))) = '" + cityEscaped + "'";
                    }
                    var customGeoRows = _db.Database.SqlQuery<SitterAvailabilityCoordsDto>(customGeoSql).ToList();
                    geoRows.AddRange(customGeoRows);
                }

                var geoBySitter = geoRows
                    .Where(g => g.Sitter_ID.HasValue)
                    .GroupBy(g => g.Sitter_ID.Value)
                    .ToDictionary(g => g.Key, g => g.ToList());

                finalSitters = finalSitters.Where(s =>
                {
                    // Priority 1: Authoritative work area & radius on dbo.Babysitter.
                    // Applies uniformly across weekly recurring, one-time custom-date, and legacy availability.
                    if (workAreaMap.TryGetValue(s.Sitter_ID, out var wa) && wa != null && wa.HasWorkArea)
                    {
                        var waDist = GeoHelper.HaversineDistanceKm(
                            dto.Latitude.Value, dto.Longitude.Value,
                            wa.Latitude.Value, wa.Longitude.Value);

                        if (waDist <= wa.RadiusKm.Value)
                        {
                            s.DistanceKm = Math.Round(waDist, 2);
                            return true;
                        }

                        Trace.TraceWarning(
                            "[MatchingSearch] Sitter {0} rejected by authoritative work area: dist={1:F2}km > radius={2:F2}km",
                            s.Sitter_ID, waDist, wa.RadiusKm.Value);
                        return false;
                    }

                    // Priority 2 (legacy fallback when sitter has no authoritative work area)
                    List<SitterAvailabilityCoordsDto> rows;
                    if (!geoBySitter.TryGetValue(s.Sitter_ID, out rows) || rows.Count == 0)
                        return true; // rule 1

                    var withCoords = rows.Where(r => r.Latitude.HasValue && r.Longitude.HasValue).ToList();
                    if (withCoords.Count == 0)
                        return true; // rule 2

                    double? shortest = null;
                    foreach (var r in withCoords)
                    {
                        var dist = GeoHelper.HaversineDistanceKm(
                            dto.Latitude.Value, dto.Longitude.Value,
                            r.Latitude.Value, r.Longitude.Value);

                        if (r.RadiusKm.HasValue && dist <= r.RadiusKm.Value &&
                            (!shortest.HasValue || dist < shortest.Value))
                            shortest = dist;
                    }

                    if (shortest.HasValue)
                    {
                        s.DistanceKm = Math.Round(shortest.Value, 2);
                        return true; // rule 3
                    }

                    var radiusRejected = !withCoords.Any(r => !r.RadiusKm.HasValue);
                    if (radiusRejected)
                    {
                        Trace.TraceWarning(
                            "[MatchingSearch] Sitter {0} rejected: location/radius mismatch. Parent at ({1:F6},{2:F6}), sitter rows: {3}",
                            s.Sitter_ID, dto.Latitude.Value, dto.Longitude.Value,
                            string.Join("; ", withCoords.Select(r => $"({r.Latitude:F6},{r.Longitude:F6}) r={r.RadiusKm}")));
                    }
                    return withCoords.Any(r => !r.RadiusKm.HasValue); // rule 4
                }).ToList();
            }

            // API-B Fallback pattern: If no exact schedule/slot match is found and fallback is requested,
            // return sitters in that city who meet the rating and experience requirements with a notification message.
            if (!finalSitters.Any() && dto.EnableFallback && sitters.Any())
            {
                foreach (var s in sitters)
                {
                    s.Message = "Schedule not found, showing all babysitters";
                }
                return sitters
                    .OrderByDescending(s => s.Rating)
                    .ThenByDescending(s => s.AcceptsMultipleChildren ? 1 : 0)
                    .ToList();
            }

            return finalSitters
                .OrderByDescending(s => s.Rating)
                .ThenByDescending(s => s.AcceptsMultipleChildren ? 1 : 0)
                .ToList();
        }

        public List<MatchingJobDto> GetJobRequestsForSitter(int sitterId)
        {
            var availability = _db.SitterAvailabilities
                .Where(sa => sa.Sitter_ID == sitterId && !sa.IsDeleted)
                .Select(sa => new { sa.AvailableDate, sa.Slot_ID, sa.City })
                .ToList();

            var availabilityGroups = availability
                .GroupBy(a => new { a.AvailableDate, a.City })
                .Select(g => new
                {
                    Date = g.Key.AvailableDate,
                    City = g.Key.City,
                    SlotIds = g.Select(x => x.Slot_ID).ToList()
                })
                .ToList();

            // Pre-computed constant for EF6 translation
            string openStatus = JobStatus.Open.ToDisplayString();

            // Geo data for this sitter's availability rows (outside the EDMX — raw SQL)
            var availRows = _db.Database.SqlQuery<SitterAvailabilityCoordsDto>(
                "SELECT Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm " +
                "FROM SitterAvailability WHERE IsDeleted = 0 AND Sitter_ID = @p0",
                sitterId).ToList();

            if (_featureEnabled)
            {
                var recGeo = _db.Database.SqlQuery<SitterAvailabilityCoordsDto>(
                    "SELECT Rule_ID AS Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm " +
                    "FROM SitterRecurringRule WHERE IsDeleted = 0 AND IsActive = 1 AND Sitter_ID = @p0",
                    sitterId).ToList();
                availRows.AddRange(recGeo);
            }

            var matchingJobs = new List<MatchingJobDto>();

            foreach (var avail in availabilityGroups)
            {
                if (avail.Date.HasValue && SitterDayOffHelper.IsDateOff(_db, sitterId, avail.Date.Value.Date))
                    continue;

                var jobsOnDate = _db.Jobs
                    .Where(j => !j.IsDeleted
                             && (j.Parent == null || !j.Parent.IsDeleted)
                             && j.Status == openStatus
                             && DbFunctions.TruncateTime(j.JobDate) == DbFunctions.TruncateTime(avail.Date))
                    .ToList();

                var matchingJobsForThisDate = jobsOnDate.Where(job =>
                {
                    if (job.Parent_ID.HasValue && ParentSitterPreferenceHelper.IsSitterBlockedByParent(_db, job.Parent_ID.Value, sitterId))
                        return false;

                    var jg = _db.Database.SqlQuery<JobCoordsDto>(
                        "SELECT Job_ID, Latitude, Longitude FROM Job WHERE Job_ID = @p0",
                        job.Job_ID).FirstOrDefault();

                    var availOnDate = availRows
                        .Where(a => a.Sitter_ID == sitterId
                                 && a.Latitude.HasValue
                                 && a.Longitude.HasValue
                                 && a.RadiusKm.HasValue)
                        .ToList();

                    if (jg != null && jg.Latitude.HasValue && jg.Longitude.HasValue && availOnDate.Any())
                    {
                        foreach (var a in availOnDate)
                        {
                            var dist = GeoHelper.HaversineDistanceKm(
                                a.Latitude.Value, a.Longitude.Value,
                                jg.Latitude.Value, jg.Longitude.Value);
                            if (dist <= a.RadiusKm.Value)
                                return true;
                        }
                        return false;
                    }

                    return string.Equals(
                        (job.City ?? "").Trim(),
                        (avail.City ?? "").Trim(),
                        StringComparison.OrdinalIgnoreCase);
                }).ToList();

                foreach (var job in matchingJobsForThisDate)
                {
                    var jobSlotIds = _db.JobTimeSlots
                        .Where(js => js.Job_ID == job.Job_ID && js.Slot_ID.HasValue)
                        .Select(js => js.Slot_ID.Value)
                        .ToList();

                    bool allSlotsAvailable = jobSlotIds.All(slot => avail.SlotIds.Contains(slot));
                    if (allSlotsAvailable)
                    {
                        matchingJobs.Add(new MatchingJobDto
                        {
                            Job_ID = job.Job_ID,
                            Title = job.Title,
                            Description = job.Description,
                            JobDate = job.JobDate,
                            City = job.City,
                            Payment = job.Payment,
                            Status = job.Status,
                            RequiredSlotIds = jobSlotIds.Select(id => (int?)id).ToList(),
                            ParentName = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.FullName : "Deactivated Parent",
                            ParentPhone = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.PhoneNumber : null,
                            ChildName = (job.Child != null && !job.Child.IsDeleted) ? job.Child.ChildName : "Unknown Child"
                        });
                    }
                }
            }

            // Recurring availability job requests (when feature flag enabled)
            if (_featureEnabled)
            {
                var activeRules = _db.Database.SqlQuery<RecurringSlotRow>(
                    "SELECT Rule_ID AS RuleId, Sitter_ID AS SitterId, CAST(Weekday AS int) AS Weekday, " +
                    "StartTime, EndTime, EffectiveStart, EffectiveEnd, " +
                    "IsActive, IsDeleted, City, Latitude, Longitude, RadiusKm, HourlyRate " +
                    "FROM SitterRecurringRule WHERE Sitter_ID = @p0 AND IsDeleted = 0 AND IsActive = 1",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId }).ToList();

                if (activeRules.Count > 0)
                {
                    var allTimeSlots = _db.TimeSlots.Where(ts => !ts.IsDeleted).ToList();
                    var minEff = activeRules.Min(r => r.EffectiveStart);
                    var maxEff = activeRules.Max(r => r.EffectiveEnd);

                    var openJobs = _db.Jobs
                        .Where(j => !j.IsDeleted
                                 && (j.Parent == null || !j.Parent.IsDeleted)
                                 && j.Status == openStatus
                                 && j.JobDate >= minEff
                                 && j.JobDate <= maxEff)
                        .ToList();

                    foreach (var job in openJobs)
                    {
                        int weekday = (int)job.JobDate.DayOfWeek;
                        DateTime jDate = job.JobDate.Date;

                        var matchingRules = activeRules.Where(r =>
                            r.Weekday == weekday &&
                            r.EffectiveStart.Date <= jDate &&
                            r.EffectiveEnd.Date >= jDate
                        ).ToList();

                        if (matchingRules.Count == 0) continue;

                        var jobSlotIds = _db.JobTimeSlots
                            .Where(js => js.Job_ID == job.Job_ID && js.Slot_ID.HasValue)
                            .Select(js => js.Slot_ID.Value)
                            .ToList();

                        var requiredSlots = allTimeSlots.Where(ts => jobSlotIds.Contains(ts.Slot_ID)).ToList();

                        bool covers = requiredSlots.All(slot =>
                            slot.StartTime.HasValue && slot.EndTime.HasValue &&
                            matchingRules.Any(r => r.StartTime <= slot.StartTime.Value && r.EndTime >= slot.EndTime.Value));

                        if (covers)
                        {
                            var jg = _db.Database.SqlQuery<JobCoordsDto>(
                                "SELECT Job_ID, Latitude, Longitude FROM Job WHERE Job_ID = @p0",
                                job.Job_ID).FirstOrDefault();

                            var coordsWithGeo = availRows
                                .Where(a => a.Latitude.HasValue && a.Longitude.HasValue && a.RadiusKm.HasValue)
                                .ToList();

                            bool locationOk = false;
                            if (jg != null && jg.Latitude.HasValue && jg.Longitude.HasValue && coordsWithGeo.Any())
                            {
                                foreach (var a in coordsWithGeo)
                                {
                                    var dist = GeoHelper.HaversineDistanceKm(
                                        a.Latitude.Value, a.Longitude.Value,
                                        jg.Latitude.Value, jg.Longitude.Value);
                                    if (dist <= a.RadiusKm.Value)
                                    {
                                        locationOk = true;
                                        break;
                                    }
                                }
                            }
                            else
                            {
                                locationOk = matchingRules.Any(r => string.IsNullOrEmpty(job.City) || r.City == null ||
                                                                    string.Equals(r.City.Trim(), (job.City ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                            }

                            if (locationOk)
                            {
                                matchingJobs.Add(new MatchingJobDto
                                {
                                    Job_ID = job.Job_ID,
                                    Title = job.Title,
                                    Description = job.Description,
                                    JobDate = job.JobDate,
                                    City = job.City,
                                    Payment = job.Payment,
                                    Status = job.Status,
                                    RequiredSlotIds = jobSlotIds.Select(id => (int?)id).ToList(),
                                    ParentName = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.FullName : "Deactivated Parent",
                                    ParentPhone = (job.Parent != null && !job.Parent.IsDeleted) ? job.Parent.PhoneNumber : null,
                                    ChildName = (job.Child != null && !job.Child.IsDeleted) ? job.Child.ChildName : "Unknown Child"
                                });
                            }
                        }
                    }
                }
            }

            var result = matchingJobs.GroupBy(j => j.Job_ID).Select(g => g.First()).ToList();
            return result;
        }

        public SitterDTO GetBabysitterDetails(int id)
        {
            var s = _db.Babysitters.FirstOrDefault(b => b.Sitter_ID == id && !b.IsDeleted);
            if (s == null) return null;

            // Pre-computed constant for EF6 translation
            string sitterRole = UserRole.Sitter.ToDisplayString();

            var childPrefs = ChildEligibilityHelper.GetSitterChildPreferences(_db, id);
            var dto = new SitterDTO
            {
                Sitter_ID = s.Sitter_ID,
                FullName = s.FullName,
                HourlyRate = s.HourlyRate ?? 0,
                ExperienceYears = s.ExperienceYears ?? 0,
                PictureAddress = s.PictureAddress,
                EmailAddress = s.EmailAddress,
                PhoneNumber = s.PhoneNumber,
                DOB = s.DOB,
                Age = SitterEligibilityHelper.ComputeAge(s.DOB, DateTime.UtcNow),
                Gender = SitterEligibilityHelper.GetSitterGender(_db, id),
                PreferredChildMinAgeYears = childPrefs.MinChildAgeYears,
                PreferredChildMaxAgeYears = childPrefs.MaxChildAgeYears,
                PreferredChildGender = childPrefs.PreferredChildGender,
                AcceptsMultipleChildren = childPrefs.AcceptsMultipleChildren,
                MaxChildrenPerBooking = childPrefs.MaxChildrenPerBooking,
                AvailabilityStatus = string.IsNullOrWhiteSpace(s.AvailabilityStatus) ? SitterEligibilityHelper.StatusAvailable : s.AvailabilityStatus,
                Rating = _db.Reviews
                    .Where(r => !r.IsDeleted && r.ReviewFor_ID == s.Sitter_ID && r.ReviewForRole == sitterRole)
                    .Average(r => (decimal?)r.Rating) ?? 0
            };

            var lockoutRow = _db.Database
                .SqlQuery<SitterLockoutRow>(
                    "SELECT Sitter_ID, SitterLockedUntil FROM Babysitter WHERE Sitter_ID = @p0",
                    id)
                .FirstOrDefault();

            if (lockoutRow != null)
                dto.SitterLockedUntil = lockoutRow.SitterLockedUntil;

            if (string.Equals(ClaimsPrincipalHelper.GetRole(), UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
            {
                int callerParentId = ClaimsPrincipalHelper.GetUserId();
                if (callerParentId > 0)
                    dto.IsBlockedByParent = ParentSitterPreferenceHelper.IsSitterBlockedByParent(_db, callerParentId, id);
            }

            return dto;
        }

        public List<RecommendedSitterDto> GetRecommendations(int parentId, RecommendationQueryDto query)
        {
            if (parentId <= 0)
                return new List<RecommendedSitterDto>();

            query = query ?? new RecommendationQueryDto();
            int limit = query.Limit.HasValue ? Math.Max(1, Math.Min(25, query.Limit.Value)) : 10;

            string normalizedGenderPref = SitterEligibilityHelper.NormalizeGenderPreference(query.PreferredGender);
            if (query.MinAge.HasValue && query.MinAge.Value < 18)
                throw new ArgumentException("Minimum age preference cannot be below 18.");
            if (query.MaxAge.HasValue && query.MaxAge.Value < 18)
                throw new ArgumentException("Maximum age preference cannot be below 18.");
            if (query.MinAge.HasValue && query.MaxAge.HasValue && query.MinAge.Value > query.MaxAge.Value)
                throw new ArgumentException("Minimum age cannot exceed maximum age.");

            var blockedIds = ParentSitterPreferenceHelper.GetBlockedSitterIds(_db, parentId);
            var favoriteIds = new HashSet<int>(
                ParentSitterPreferenceHelper.GetFavoriteSitters(_db, parentId)
                    .Select(f => f.SitterId));

            bool hasWindow = !string.IsNullOrWhiteSpace(query.StartDate)
                && !string.IsNullOrWhiteSpace(query.StartTime)
                && !string.IsNullOrWhiteSpace(query.EndTime);

            List<SitterDTO> candidates;
            if (hasWindow)
            {
                string effectiveEnd = string.IsNullOrWhiteSpace(query.EndDate) ? query.StartDate : query.EndDate;
                candidates = SearchSitters(new SearchSittersDTO
                {
                    City = query.City,
                    Latitude = query.Latitude,
                    Longitude = query.Longitude,
                    StartDate = query.StartDate,
                    EndDate = effectiveEnd,
                    StartTime = query.StartTime,
                    EndTime = query.EndTime,
                    AvailabilityType = "One Day",
                    MinAge = query.MinAge,
                    MaxAge = query.MaxAge,
                    PreferredGender = normalizedGenderPref
                });

                if (blockedIds.Count > 0)
                    candidates = candidates.Where(c => !blockedIds.Contains(c.Sitter_ID)).ToList();
            }
            else
            {
                var baseQuery = _db.Babysitters.Where(s => !s.IsDeleted
                    && (s.AvailabilityStatus == null || s.AvailabilityStatus.Trim().ToLower() != "paused"));

                if (!string.IsNullOrWhiteSpace(query.City) && (!query.Latitude.HasValue || !query.Longitude.HasValue))
                {
                    string cityLower = query.City.Trim().ToLower();
                    baseQuery = baseQuery.Where(s => _db.SitterAvailabilities.Any(sa =>
                        !sa.IsDeleted && sa.Sitter_ID == s.Sitter_ID &&
                        sa.City != null && sa.City.ToLower().Contains(cityLower)));
                }

                var rawSitters = baseQuery.ToList();
                if (blockedIds.Count > 0)
                    rawSitters = rawSitters.Where(s => !blockedIds.Contains(s.Sitter_ID)).ToList();

                var sitterIdsAll = rawSitters.Select(s => s.Sitter_ID).ToList();
                var lockedSet = new HashSet<int>();
                if (sitterIdsAll.Count > 0)
                {
                    var lockedRows = _db.Database.SqlQuery<SitterLockoutRow>(
                        "SELECT Sitter_ID, SitterLockedUntil FROM Babysitter WHERE Sitter_ID IN (" + string.Join(",", sitterIdsAll) + ")")
                        .ToList();
                    foreach (var lr in lockedRows)
                    {
                        if (lr.SitterLockedUntil.HasValue && lr.SitterLockedUntil.Value > DateTime.UtcNow)
                            lockedSet.Add(lr.Sitter_ID);
                    }
                }

                var genders = SitterEligibilityHelper.GetSitterGenders(_db, sitterIdsAll);
                var nowUtc = DateTime.UtcNow;

                candidates = new List<SitterDTO>();
                foreach (var s in rawSitters)
                {
                    if (lockedSet.Contains(s.Sitter_ID))
                        continue;

                    string g = genders.ContainsKey(s.Sitter_ID) ? genders[s.Sitter_ID] : null;
                    if (!SitterEligibilityHelper.MatchesEligibility(s.DOB, g, query.MinAge, query.MaxAge, normalizedGenderPref, out _))
                        continue;

                    candidates.Add(new SitterDTO
                    {
                        Sitter_ID = s.Sitter_ID,
                        FullName = s.FullName,
                        HourlyRate = s.HourlyRate ?? 0,
                        ExperienceYears = s.ExperienceYears ?? 0,
                        PictureAddress = s.PictureAddress,
                        DOB = s.DOB,
                        Age = SitterEligibilityHelper.ComputeAge(s.DOB, nowUtc),
                        Gender = g,
                        AvailabilityStatus = string.IsNullOrWhiteSpace(s.AvailabilityStatus) ? SitterEligibilityHelper.StatusAvailable : s.AvailabilityStatus,
                        City = query.City
                    });
                }

                if (query.Latitude.HasValue && query.Longitude.HasValue && candidates.Count > 0)
                {
                    var candIds = string.Join(",", candidates.Select(c => c.Sitter_ID));
                    var geoRows = _db.Database.SqlQuery<SitterAvailabilityCoordsDto>(
                        "SELECT Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm FROM SitterAvailability WHERE IsDeleted = 0 AND Sitter_ID IN (" + candIds + ")").ToList();
                    if (_featureEnabled)
                    {
                        geoRows.AddRange(_db.Database.SqlQuery<SitterAvailabilityCoordsDto>(
                            "SELECT Rule_ID AS Availability_ID, Sitter_ID, Latitude, Longitude, RadiusKm FROM SitterRecurringRule WHERE IsDeleted = 0 AND IsActive = 1 AND Sitter_ID IN (" + candIds + ")").ToList());
                    }

                    var geoBySitter = geoRows.Where(r => r.Sitter_ID.HasValue)
                        .GroupBy(r => r.Sitter_ID.Value)
                        .ToDictionary(g => g.Key, g => g.ToList());

                    candidates = candidates.Where(c =>
                    {
                        if (!geoBySitter.TryGetValue(c.Sitter_ID, out var rows) || rows.Count == 0)
                            return true;
                        var withCoords = rows.Where(r => r.Latitude.HasValue && r.Longitude.HasValue).ToList();
                        if (withCoords.Count == 0)
                            return true;
                        double? shortest = null;
                        foreach (var r in withCoords)
                        {
                            double d = GeoHelper.HaversineDistanceKm(query.Latitude.Value, query.Longitude.Value, r.Latitude.Value, r.Longitude.Value);
                            if (r.RadiusKm.HasValue && d <= r.RadiusKm.Value)
                            {
                                if (!shortest.HasValue || d < shortest.Value)
                                    shortest = d;
                            }
                        }
                        if (withCoords.All(r => !r.RadiusKm.HasValue))
                            return true;
                        if (!shortest.HasValue)
                            return false;
                        c.DistanceKm = Math.Round(shortest.Value, 1);
                        return true;
                    }).ToList();
                }
            }

            if (candidates.Count == 0)
                return new List<RecommendedSitterDto>();

            var finalIds = candidates.Select(c => c.Sitter_ID).ToList();
            string sitterRole = UserRole.Sitter.ToDisplayString();
            string completedStatus = JobStatus.Completed.ToDisplayString();
            DateTime today = DateTime.Today;

            var reviewStats = _db.Reviews
                .Where(r => !r.IsDeleted && r.ReviewForRole == sitterRole && finalIds.Contains(r.ReviewFor_ID))
                .GroupBy(r => r.ReviewFor_ID)
                .Select(g => new { SitterId = g.Key, Avg = g.Average(r => (double)r.Rating), Count = g.Count() })
                .ToDictionary(x => x.SitterId, x => x);

            var completedBySitter = _db.Jobs
                .Where(j => !j.IsDeleted && j.Parent_ID == parentId && j.AssignedSitter_ID.HasValue && finalIds.Contains(j.AssignedSitter_ID.Value) && j.Status == completedStatus)
                .GroupBy(j => j.AssignedSitter_ID.Value)
                .Select(g => new { SitterId = g.Key, Count = g.Count() })
                .ToDictionary(x => x.SitterId, x => x.Count);

            HashSet<int> sittersWithUpcomingAvail = null;
            if (!hasWindow)
            {
                var oneOffDates = _db.SitterAvailabilities
                    .Where(sa => !sa.IsDeleted && sa.Sitter_ID.HasValue && finalIds.Contains(sa.Sitter_ID.Value) && sa.AvailableDate.HasValue && sa.AvailableDate >= today)
                    .Select(sa => new { SitterId = sa.Sitter_ID.Value, Date = sa.AvailableDate.Value })
                    .ToList();

                DateTime horizonEnd = today.AddDays(90);
                if (oneOffDates.Any())
                {
                    var maxOneOff = oneOffDates.Max(x => x.Date).Date;
                    if (maxOneOff > horizonEnd) horizonEnd = maxOneOff;
                }

                var daysOffMap = SitterDayOffHelper.GetDaysOffMap(_db, finalIds, today, horizonEnd);
                sittersWithUpcomingAvail = new HashSet<int>(
                    oneOffDates
                        .Where(x => !daysOffMap.Contains((x.SitterId, x.Date.Date)))
                        .Select(x => x.SitterId));

                if (_featureEnabled && finalIds.Count > 0)
                {
                    var recRules = GetActiveRecurringRules(finalIds, today, horizonEnd);
                    foreach (var group in recRules.GroupBy(r => r.SitterId))
                    {
                        if (sittersWithUpcomingAvail.Contains(group.Key)) continue;
                        bool hasEligibleDate = false;
                        foreach (var rule in group)
                        {
                            var start = rule.EffectiveStart.Date > today ? rule.EffectiveStart.Date : today;
                            var end = rule.EffectiveEnd.Date < horizonEnd ? rule.EffectiveEnd.Date : horizonEnd;
                            if (end < start) continue;

                            int offset = ((rule.Weekday - (int)start.DayOfWeek) + 7) % 7;
                            for (var d = start.AddDays(offset); d <= end; d = d.AddDays(7))
                            {
                                if (!daysOffMap.Contains((group.Key, d)))
                                {
                                    hasEligibleDate = true;
                                    break;
                                }
                            }
                            if (hasEligibleDate) break;
                        }
                        if (hasEligibleDate)
                            sittersWithUpcomingAvail.Add(group.Key);
                    }
                }
            }

            bool hasEligibilityFilter = query.MinAge.HasValue || query.MaxAge.HasValue || !string.IsNullOrWhiteSpace(normalizedGenderPref);
            var results = new List<RecommendedSitterDto>();

            foreach (var c in candidates)
            {
                double score = 0.0;
                var reasons = new List<string>();

                bool hasAvail;
                if (hasWindow)
                {
                    hasAvail = c.AvailableCount > 0;
                    if (c.TotalRequestedCount > 0 && c.AvailableCount > 0)
                    {
                        score += 30.0 * ((double)c.AvailableCount / c.TotalRequestedCount);
                        reasons.Add($"Available for {c.AvailableCount} of {c.TotalRequestedCount} requested period(s)");
                    }
                }
                else
                {
                    hasAvail = sittersWithUpcomingAvail != null && sittersWithUpcomingAvail.Contains(c.Sitter_ID);
                    if (hasAvail)
                    {
                        score += 20.0;
                        reasons.Add("Has upcoming availability");
                    }
                }

                if (c.DistanceKm.HasValue)
                {
                    double geoPts = 20.0 * Math.Max(0.0, 1.0 - (c.DistanceKm.Value / 25.0));
                    score += geoPts;
                    reasons.Add($"{c.DistanceKm.Value:0.0} km away");
                }

                decimal avgRating = 0m;
                int reviewsCount = 0;
                if (reviewStats.TryGetValue(c.Sitter_ID, out var stat) && stat.Count > 0)
                {
                    avgRating = Math.Round((decimal)stat.Avg, 2);
                    reviewsCount = stat.Count;
                    score += (stat.Avg / 5.0) * 20.0 + Math.Min(5.0, stat.Count);
                    reasons.Add($"Rated {avgRating:0.0} ★ ({reviewsCount} {(reviewsCount == 1 ? "review" : "reviews")})");
                }

                int completedCount = completedBySitter.TryGetValue(c.Sitter_ID, out var cc) ? cc : 0;
                if (completedCount > 0)
                {
                    score += Math.Min(15.0, completedCount * 5.0);
                    reasons.Add($"Completed {completedCount} past {(completedCount == 1 ? "booking" : "bookings")} with you");
                }

                bool isFav = favoriteIds.Contains(c.Sitter_ID);
                if (isFav)
                {
                    score += 10.0;
                    reasons.Add("In your favorites");
                }

                if (hasEligibilityFilter)
                    reasons.Add("Matches your age/gender preferences");

                if (reasons.Count == 0)
                    reasons.Add("Active verified caregiver profile");

                results.Add(new RecommendedSitterDto
                {
                    Sitter_ID = c.Sitter_ID,
                    FullName = c.FullName,
                    HourlyRate = c.HourlyRate,
                    ExperienceYears = c.ExperienceYears,
                    PictureAddress = c.PictureAddress,
                    Rating = avgRating,
                    ReviewsCount = reviewsCount,
                    EmailAddress = c.EmailAddress,
                    PhoneNumber = c.PhoneNumber,
                    DOB = c.DOB,
                    Age = c.Age,
                    Gender = c.Gender,
                    AvailabilityStatus = c.AvailabilityStatus,
                    IsBlockedByParent = false,
                    City = c.City,
                    DistanceKm = c.DistanceKm,
                    IsCommitted = c.IsCommitted,
                    AvailableCount = c.AvailableCount,
                    BookedCount = c.BookedCount,
                    UnavailableCount = c.UnavailableCount,
                    TotalRequestedCount = c.TotalRequestedCount,
                    AvailableDateCount = c.AvailableDateCount,
                    TotalRequestedDateCount = c.TotalRequestedDateCount,
                    AvailabilitySummary = c.AvailabilitySummary,
                    AvailabilityBreakdown = c.AvailabilityBreakdown,
                    RecommendationScore = Math.Round(score, 1),
                    IsFavorite = isFav,
                    CompletedBookingsWithParent = completedCount,
                    HasAvailability = hasAvail,
                    MatchReasons = reasons
                });
            }

            return results
                .OrderByDescending(r => r.RecommendationScore)
                .ThenByDescending(r => r.Rating)
                .ThenByDescending(r => r.CompletedBookingsWithParent)
                .ThenByDescending(r => r.ExperienceYears)
                .ThenBy(r => r.Sitter_ID)
                .Take(limit)
                .ToList();
        }

        private sealed class RecurringSlotRow
        {
            public int RuleId { get; set; }
            public int SitterId { get; set; }
            public int Weekday { get; set; }
            public TimeSpan StartTime { get; set; }
            public TimeSpan EndTime { get; set; }
            public DateTime EffectiveStart { get; set; }
            public DateTime EffectiveEnd { get; set; }
            public bool IsActive { get; set; }
            public bool IsDeleted { get; set; }
            public string City { get; set; }
            public double? Latitude { get; set; }
            public double? Longitude { get; set; }
            public double? RadiusKm { get; set; }
            public decimal? HourlyRate { get; set; }
        }

        private List<RecurringSlotRow> GetActiveRecurringRules(List<int> candidateSitterIds, DateTime minDate, DateTime maxDate)
        {
            if (!_featureEnabled || candidateSitterIds == null || candidateSitterIds.Count == 0)
                return new List<RecurringSlotRow>();

            var paramNames = new List<string>();
            var sqlParams = new List<object>
            {
                new SqlParameter("@pMinDate", SqlDbType.Date) { Value = minDate.Date },
                new SqlParameter("@pMaxDate", SqlDbType.Date) { Value = maxDate.Date }
            };

            for (int i = 0; i < candidateSitterIds.Count; i++)
            {
                string pName = "@s" + i;
                paramNames.Add(pName);
                sqlParams.Add(new SqlParameter(pName, SqlDbType.Int) { Value = candidateSitterIds[i] });
            }

            string sql = "SELECT Rule_ID AS RuleId, Sitter_ID AS SitterId, CAST(Weekday AS int) AS Weekday, " +
                         "StartTime, EndTime, EffectiveStart, EffectiveEnd, " +
                         "IsActive, IsDeleted, City, Latitude, Longitude, RadiusKm, HourlyRate " +
                         "FROM SitterRecurringRule " +
                         "WHERE IsDeleted = 0 AND IsActive = 1 " +
                         "  AND EffectiveStart <= @pMaxDate " +
                         "  AND EffectiveEnd >= @pMinDate " +
                         "  AND Sitter_ID IN (" + string.Join(",", paramNames) + ")";

            return _db.Database.SqlQuery<RecurringSlotRow>(sql, sqlParams.ToArray()).ToList();
        }

        private sealed class BookedSlotRow
        {
            public int Sitter_ID { get; set; }
            public DateTime JobDate { get; set; }
            public int Slot_ID { get; set; }
        }

        private HashSet<(int SitterId, DateTime Date, int SlotId)> LoadConfirmedBookedSlots(
            int[] sitterIds,
            List<DateTime> dates,
            List<int> slotIds)
        {
            var booked = new HashSet<(int, DateTime, int)>();
            if (sitterIds == null || sitterIds.Length == 0 || dates == null || dates.Count == 0 || slotIds == null || slotIds.Count == 0)
                return booked;

            var minDate = dates.Min(d => d.Date);
            var maxDate = dates.Max(d => d.Date);
            var sitterIn = string.Join(",", sitterIds.Distinct());
            var slotIn = string.Join(",", slotIds.Distinct());

            // 1. Direct assigned / in-progress / arrived jobs
            var assignedRows = _db.Database.SqlQuery<BookedSlotRow>(
                "SELECT j.AssignedSitter_ID AS Sitter_ID, CAST(j.JobDate AS DATE) AS JobDate, jts.Slot_ID " +
                "FROM Job j " +
                "INNER JOIN JobTimeSlot jts ON jts.Job_ID = j.Job_ID " +
                "WHERE j.IsDeleted = 0 " +
                "  AND j.AssignedSitter_ID IN (" + sitterIn + ") " +
                "  AND j.Status IN ('Assigned', 'In Progress', 'Sitter Arrived') " +
                "  AND CAST(j.JobDate AS DATE) >= @p0 AND CAST(j.JobDate AS DATE) <= @p1 " +
                "  AND jts.Slot_ID IN (" + slotIn + ")",
                new SqlParameter("@p0", SqlDbType.Date) { Value = minDate },
                new SqlParameter("@p1", SqlDbType.Date) { Value = maxDate })
                .ToList();

            foreach (var r in assignedRows)
                booked.Add((r.Sitter_ID, r.JobDate.Date, r.Slot_ID));

            // 2. Confirmed accepted invitations (pending 'Invited' requests do NOT reserve availability)
            var acceptedRows = _db.Database.SqlQuery<BookedSlotRow>(
                "SELECT i.Sitter_ID, CAST(j.JobDate AS DATE) AS JobDate, jts.Slot_ID " +
                "FROM JobInvitation i " +
                "INNER JOIN Job j ON j.Job_ID = i.Job_ID " +
                "INNER JOIN JobTimeSlot jts ON jts.Job_ID = j.Job_ID " +
                "WHERE i.Sitter_ID IN (" + sitterIn + ") " +
                "  AND i.Status = 'Accepted' " +
                "  AND j.IsDeleted = 0 AND j.Status <> 'Cancelled' " +
                "  AND CAST(j.JobDate AS DATE) >= @p0 AND CAST(j.JobDate AS DATE) <= @p1 " +
                "  AND jts.Slot_ID IN (" + slotIn + ")",
                new SqlParameter("@p0", SqlDbType.Date) { Value = minDate },
                new SqlParameter("@p1", SqlDbType.Date) { Value = maxDate })
                .ToList();

            foreach (var r in acceptedRows)
                booked.Add((r.Sitter_ID, r.JobDate.Date, r.Slot_ID));

            return booked;
        }

        private bool HasConflictingJobs(int sitterId, DateTime date, List<int> requiredSlotIds, bool requireCommuteBuffer = false)
        {
            if (requiredSlotIds == null || !requiredSlotIds.Any())
                return false;

            // Half-open interval overlap: slots directly represent the requested hours.
            // Adjacent bookings (e.g. 10-2 and 2-5) have disjoint slot sets and do NOT conflict.
            var conflictSlots = requiredSlotIds.Distinct().ToList();
            var dateOnly = date.Date;

            // Pre-computed constants for EF6 translation
            string assignedStatus = JobStatus.Assigned.ToDisplayString();
            string inProgressStatus = JobStatus.InProgress.ToDisplayString();
            string arrivedStatus = JobStatus.SitterArrived.ToDisplayString();

            // 1. Direct assigned jobs
            bool hasAssignedConflict = _db.Jobs.Any(j =>
                !j.IsDeleted &&
                j.AssignedSitter_ID == sitterId &&
                j.Status != "Cancelled" &&
                (j.Status == assignedStatus || j.Status == inProgressStatus || j.Status == arrivedStatus) &&
                DbFunctions.TruncateTime(j.JobDate) == DbFunctions.TruncateTime(dateOnly) &&
                _db.JobTimeSlots.Any(js =>
                    js.Job_ID == j.Job_ID &&
                    js.Slot_ID.HasValue &&
                    conflictSlots.Contains(js.Slot_ID.Value)
                )
            );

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
                "  AND jts.Slot_ID IN (" + slotInList + ")";

            int acceptedCount = _db.Database.SqlQuery<int>(
                sql,
                new SqlParameter("@p0", sitterId),
                new SqlParameter("@p1", dateOnly)).FirstOrDefault();

            return acceptedCount > 0;
        }

        /// <summary>
        /// Resolves the hourly rate a parent should see for this sitter.
        /// Prefers the most recent live SitterAvailability row whose
        /// AvailableDate falls inside the requested [StartDate, EndDate]
        /// window (that is the rate the sitter set on Set Availability),
        /// followed by any active matching recurring rule rate,
        /// and falls back to the sitter's own default signup rate when no
        /// dated rate exists. Read fresh on every search — never cached.
        /// </summary>
        private decimal ResolveRate(Babysitter s, SearchSittersDTO dto)
        {
            if (s == null)
                return 0;

            DateTime rangeStart;
            DateTime rangeEnd;

            if (dto == null || !DateTime.TryParse(dto.StartDate, out rangeStart))
                rangeStart = DateTime.MinValue;

            if (dto == null || !DateTime.TryParse(dto.EndDate, out rangeEnd))
                rangeEnd = rangeStart;

            var sitterId = s.Sitter_ID;

            var row = _db.SitterAvailabilities
                .Where(a => a.Sitter_ID == sitterId
                         && !a.IsDeleted
                         && a.AvailableDate >= rangeStart
                         && a.AvailableDate <= rangeEnd
                         && a.HourlyRate != null)
                .OrderByDescending(a => a.Availability_ID)
                .FirstOrDefault();

            if (row != null && row.HourlyRate.HasValue && row.HourlyRate.Value > 0)
                return row.HourlyRate.Value;

            if (_featureEnabled)
            {
                var recRate = _db.Database.SqlQuery<decimal?>(
                    "SELECT TOP 1 HourlyRate FROM SitterRecurringRule " +
                    "WHERE Sitter_ID = @p0 AND IsDeleted = 0 AND IsActive = 1 " +
                    "  AND HourlyRate IS NOT NULL AND HourlyRate > 0 " +
                    "  AND EffectiveStart <= @p1 AND EffectiveEnd >= @p2 " +
                    "ORDER BY Rule_ID DESC",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                    new SqlParameter("@p1", SqlDbType.Date) { Value = rangeEnd.Date },
                    new SqlParameter("@p2", SqlDbType.Date) { Value = rangeStart.Date })
                    .FirstOrDefault();

                if (recRate.HasValue && recRate.Value > 0)
                    return recRate.Value;
            }

            // Fall back to the sitter's default signup rate.
            return s.HourlyRate ?? 0;
        }

        public void Dispose()
        {
            if (_ownsContext)
            {
                _db.Dispose();
            }
        }
    }
}
