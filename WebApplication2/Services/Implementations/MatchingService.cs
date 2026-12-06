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

            if (job.Parent_ID != currentUserId)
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

            var query = _db.Babysitters.Where(s => !s.IsDeleted);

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

            var sitters = query.ToList().Select(s => new SitterDTO
            {
                Sitter_ID = s.Sitter_ID,
                FullName = s.FullName,
                HourlyRate = s.HourlyRate ?? 0,
                ExperienceYears = s.ExperienceYears ?? 0,
                PictureAddress = s.PictureAddress,
                City = filter.City,
                Rating = _db.Reviews
                    .Where(r => !r.IsDeleted && r.ReviewFor_ID == s.Sitter_ID && r.ReviewForRole == sitterRole)
                    .Average(r => (decimal?)r.Rating) ?? 0
            }).ToList();

            if (filter.MinRating.HasValue)
                sitters = sitters.Where(s => s.Rating >= filter.MinRating).ToList();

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

            var query = _db.Babysitters.Where(s => !s.IsDeleted);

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

            var sitters = query.ToList().Select(s => new SitterDTO
            {
                Sitter_ID = s.Sitter_ID,
                FullName = s.FullName,
                HourlyRate = ResolveRate(s, dto),
                ExperienceYears = s.ExperienceYears ?? 0,
                PictureAddress = s.PictureAddress,
                City = dto.City,
                Rating = _db.Reviews
                    .Where(r => !r.IsDeleted && r.ReviewFor_ID == s.Sitter_ID && r.ReviewForRole == sitterRole)
                    .Average(r => (decimal?)r.Rating) ?? 0
            }).Where(s => s.Rating >= dto.MinRating).ToList();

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

                // Partial matching: include sitter when at least ONE requested (date, period) is Available.
                if (availableCount == 0)
                {
                    Trace.TraceWarning(
                        "[MatchingSearch] Sitter {0} excluded: 0 available periods across {1} date(s) and {2} slot(s) (booked={3}, unavailable={4}).",
                        s.Sitter_ID, datesToCheck.Count, requiredSlots.Count, bookedCount, unavailableCount);
                    continue;
                }

                int totalRequested = datesToCheck.Count * requiredSlots.Count;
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

                var geoBySitter = geoRows
                    .Where(g => g.Sitter_ID.HasValue)
                    .GroupBy(g => g.Sitter_ID.Value)
                    .ToDictionary(g => g.Key, g => g.ToList());

                finalSitters = finalSitters.Where(s =>
                {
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
                return sitters;
            }

            return finalSitters;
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
                var jobsOnDate = _db.Jobs
                    .Where(j => !j.IsDeleted
                             && (j.Parent == null || !j.Parent.IsDeleted)
                             && j.Status == openStatus
                             && DbFunctions.TruncateTime(j.JobDate) == DbFunctions.TruncateTime(avail.Date))
                    .ToList();

                var matchingJobsForThisDate = jobsOnDate.Where(job =>
                {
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

            return dto;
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
