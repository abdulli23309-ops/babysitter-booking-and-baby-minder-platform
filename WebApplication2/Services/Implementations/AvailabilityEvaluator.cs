using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.DTOs;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    /// <summary>
    /// Governance result: tells the caller whether a recurring schedule exists
    /// for the date and what form it takes. Never falls back to concrete availability.
    /// </summary>
    public class GovernanceResult
    {
        public GovernanceResult()
        {
            Slots = new List<int>();
            Intervals = new List<TimeInterval>();
        }

        /// <summary>True when any recurring rule (active or inactive) governs the date.</summary>
        public bool GovernsDate { get; set; }

        /// <summary>The governing source.</summary>
        public AvailabilitySource Source { get; set; }

        /// <summary>Slot IDs from active rules (empty if inactive or no slots).</summary>
        public List<int> Slots { get; set; }

        /// <summary>Time intervals from active rules.</summary>
        public List<TimeInterval> Intervals { get; set; }

        /// <summary>True when the governing schedule is inactive.</summary>
        public bool IsInactive { get; set; }
    }

    /// <summary>
    /// Shared availability evaluator used by search and booking validation.
    /// </summary>
    public class AvailabilityEvaluator : IAvailabilityEvaluator, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        private readonly bool _featureEnabled;

        // Test hooks
        internal List<RecurringRuleSlotRow> RecurringRulesForTest { get; set; }
        internal List<SitterAvailability> ConcreteAvailabilitiesForTest { get; set; }
        // Internal seam for TimeSlot injection (null = use DB)
        internal List<TimeSlot> TimeSlotsForTest { get; set; }

        public AvailabilityEvaluator()
            : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true, featureEnabledOverride: null)
        {
        }

        public AvailabilityEvaluator(
            BabySitterBooking_and_BabyMinderEntities db,
            bool ownsContext = false,
            bool? featureEnabledOverride = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
            _featureEnabled = featureEnabledOverride ?? ReadFeatureFlag();
        }

        // Internal constructor for in‑memory testing
        internal AvailabilityEvaluator(
            BabySitterBooking_and_BabyMinderEntities db,
            bool ownsContext,
            bool? featureEnabledOverride,
            List<RecurringRuleSlotRow> recurringRulesForTest,
            List<SitterAvailability> concreteAvailabilitiesForTest,
            List<TimeSlot> timeSlotsForTest = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
            _featureEnabled = featureEnabledOverride ?? ReadFeatureFlag();
            RecurringRulesForTest = recurringRulesForTest;
            ConcreteAvailabilitiesForTest = concreteAvailabilitiesForTest;
            TimeSlotsForTest = timeSlotsForTest;
        }

        private static bool ReadFeatureFlag()
        {
            return string.Equals(
                ConfigurationManager.AppSettings["EnableRecurringRules"],
                "true",
                StringComparison.OrdinalIgnoreCase);
        }

        public EffectiveAvailabilityResult GetEffectiveSlots(int sitterId, DateTime date, string city = null)
        {
            var result = new EffectiveAvailabilityResult();

            if (sitterId <= 0)
                return result;

            var dateOnly = date.Date;
            var cityLower = string.IsNullOrWhiteSpace(city) ? null : city.Trim().ToLower();

            // Governance check – only when feature is enabled
            if (_featureEnabled)
            {
                var governance = EvaluateGovernance(sitterId, dateOnly, cityLower);
                if (governance != null && governance.GovernsDate)
                {
                    return new EffectiveAvailabilityResult
                    {
                        EffectiveSlotIds = governance.Slots,
                        AvailableIntervals = governance.Intervals ?? new List<TimeInterval>(),
                        Source = governance.Source
                    };
                }
            }

            // Concrete availability fallback
            var concreteSlots = ConcreteAvailabilitiesForTest != null
                ? ConcreteAvailabilitiesForTest
                    .Where(sa => !sa.IsDeleted
                                 && sa.Sitter_ID == sitterId
                                 && sa.AvailableDate == dateOnly
                                 && sa.Slot_ID.HasValue
                                 && (cityLower == null || (sa.City != null && sa.City.Trim().ToLower() == cityLower)))
                    .Select(sa => sa.Slot_ID.Value)
                    .Distinct()
                    .ToList()
                : _db.SitterAvailabilities
                    .Where(sa => !sa.IsDeleted
                                 && sa.Sitter_ID == sitterId
                                 && sa.AvailableDate == dateOnly
                                 && sa.Slot_ID.HasValue
                                 && (cityLower == null || (sa.City != null && sa.City.Trim().ToLower() == cityLower)))
                    .Select(sa => sa.Slot_ID.Value)
                    .Distinct()
                    .ToList();

            if (concreteSlots.Count > 0)
            {
                result.Source = AvailabilitySource.Concrete;
                result.EffectiveSlotIds = concreteSlots;

                var allTimeSlots = TimeSlotsForTest ?? _db.TimeSlots
                    .Where(ts => !ts.IsDeleted && ts.StartTime.HasValue && ts.EndTime.HasValue)
                    .ToList();
                var slotMap = allTimeSlots.ToDictionary(ts => ts.Slot_ID, ts => new TimeInterval(ts.StartTime.Value, ts.EndTime.Value));
                foreach (var sid in concreteSlots)
                {
                    if (slotMap.TryGetValue(sid, out var interval))
                        result.AvailableIntervals.Add(interval);
                }
            }

            return result;
        }

        private GovernanceResult EvaluateGovernance(int sitterId, DateTime date, string cityLower)
        {
            var result = new GovernanceResult { Slots = new List<int>() };
            int dayOfWeek = (int)date.DayOfWeek;

            // Gather governing rules – test hook respects null vs empty
            var allGoverningRules = new List<RecurringRuleSlotRow>();
            if (RecurringRulesForTest != null)
            {
                allGoverningRules.AddRange(
                    RecurringRulesForTest
                        .Where(r => r.SitterId == sitterId
                                    && r.EffectiveStart <= date.Date
                                    && r.EffectiveEnd >= date.Date)
                        .ToList());
            }
            else
            {
                allGoverningRules = _db.Database.SqlQuery<RecurringRuleSlotRow>(
                    @"SELECT 
                        Rule_ID AS RuleId,
                        Sitter_ID AS SitterId,
                        CAST(Weekday AS int) AS Weekday,
                        StartTime, EndTime,
                        EffectiveStart, EffectiveEnd,
                        IsActive, IsDeleted,
                        City, Latitude, Longitude, RadiusKm, HourlyRate 
                      FROM SitterRecurringRule 
                      WHERE IsDeleted = 0 
                        AND Sitter_ID = @p0 
                        AND EffectiveStart <= @p1 
                        AND EffectiveEnd >= @p2",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId },
                    new SqlParameter("@p1", SqlDbType.Date) { Value = date.Date },
                    new SqlParameter("@p2", SqlDbType.Date) { Value = date.Date })
                    .ToList();
            }

            // D2 FIX: Weekday-scoped governance — only suppress concrete fallback
            // when a recurring rule exists for THIS SPECIFIC weekday, not any weekday.
            var weekdayRules = allGoverningRules
                .Where(r => r.Weekday == dayOfWeek)
                .ToList();

            if (weekdayRules.Count == 0)
                return null; // No rule for this weekday – concrete fallback allowed

            // Group by effective period identity for this weekday
            var groups = weekdayRules
                .GroupBy(r => new { r.EffectiveStart, r.EffectiveEnd })
                .ToList();

            if (groups.Count > 1)
            {
                result.Source = AvailabilitySource.RecurringRule;
                result.GovernsDate = true;
                result.Slots = new List<int>();
                return result; // overlapping schedules for this weekday – ambiguous
            }

            var mergedSlots = new HashSet<int>();
            var mergedIntervals = new List<TimeInterval>();
            bool hasActive = false;
            foreach (var rule in weekdayRules)
            {
                if (rule.IsActive)
                {
                    hasActive = true;
                    if (!string.IsNullOrEmpty(cityLower) && !string.IsNullOrEmpty(rule.City))
                    {
                        var rcLower = rule.City.Trim().ToLower();
                        if (rcLower != cityLower && !rcLower.Contains(cityLower) && !cityLower.Contains(rcLower))
                            continue;
                    }

                    mergedIntervals.Add(new TimeInterval(rule.StartTime, rule.EndTime));
                    var slots = DeriveSlots(rule, cityLower);
                    foreach (var sid in slots)
                        mergedSlots.Add(sid);
                }
            }

            if (hasActive)
            {
                result.Source = AvailabilitySource.RecurringRule;
                result.GovernsDate = true;
                result.Slots = mergedSlots.ToList();
                result.Intervals = mergedIntervals;
                return result;
            }
            else
            {
                result.Source = AvailabilitySource.RecurringRule;
                result.IsInactive = true;
                result.GovernsDate = true;
                result.Slots = new List<int>();
                result.Intervals = new List<TimeInterval>();
                return result;
            }
        }

        public List<EffectiveAvailabilityResult> GetEffectiveSlotsBulk(
            int[] sitterIds,
            DateTime[] dates,
            string city = null)
        {
            var results = new List<EffectiveAvailabilityResult>();

            if (sitterIds == null || sitterIds.Length == 0 || dates == null || dates.Length == 0)
                return results;

            var dateMin = dates.Min(d => d.Date);
            var dateMax = dates.Max(d => d.Date);
            var cityLower = string.IsNullOrWhiteSpace(city) ? null : city.Trim().ToLower();

            // Load recurring rules only when feature enabled
            var allRules = new List<RecurringRuleSlotRow>();
            if (_featureEnabled)
            {
                if (RecurringRulesForTest != null)
                {
                    allRules.AddRange(
                        RecurringRulesForTest
                            .Where(r => sitterIds.Contains(r.SitterId))
                            .ToList());
                }
                else
                {
                    var sitterIdList = string.Join(",", sitterIds.Distinct());
                    allRules = _db.Database.SqlQuery<RecurringRuleSlotRow>(
                        @"SELECT 
                            CAST(Rule_ID AS int) AS RuleId,
                            Sitter_ID AS SitterId,
                            CAST(Weekday AS int) AS Weekday,
                            StartTime, EndTime,
                            EffectiveStart, EffectiveEnd,
                            IsActive, IsDeleted,
                            City, Latitude, Longitude, RadiusKm, HourlyRate 
                          FROM SitterRecurringRule 
                          WHERE IsDeleted = 0 
                            AND Sitter_ID IN (" + sitterIdList + @")
                            AND EffectiveStart <= @maxEffectiveEnd 
                            AND EffectiveEnd >= @minEffectiveStart",
                        new SqlParameter("@maxEffectiveEnd", SqlDbType.Date) { Value = dateMax },
                        new SqlParameter("@minEffectiveStart", SqlDbType.Date) { Value = dateMin })
                        .ToList();
                }
            }

            // Concrete availability – test hook respects null vs empty
            var allConcrete = ConcreteAvailabilitiesForTest != null
                ? ConcreteAvailabilitiesForTest
                    .Where(sa => sa.IsDeleted == false
                                 && sa.Sitter_ID.HasValue
                                 && sitterIds.Contains(sa.Sitter_ID.Value)
                                 && sa.AvailableDate >= dateMin
                                 && sa.AvailableDate <= dateMax
                                 && sa.Slot_ID.HasValue)
                    .ToList()
                : _db.SitterAvailabilities
                    .Where(sa => sa.IsDeleted == false
                                 && sa.Sitter_ID.HasValue
                                 && sitterIds.Contains(sa.Sitter_ID.Value)
                                 && sa.AvailableDate >= dateMin
                                 && sa.AvailableDate <= dateMax
                                 && sa.Slot_ID.HasValue)
                    .ToList();

            // Group concrete by sitter/date
            var concreteBySitterDate = new Dictionary<(int? SitterId, DateTime? Date), List<int>>();
            foreach (var row in allConcrete)
            {
                if (cityLower != null)
                {
                    if (string.IsNullOrWhiteSpace(row.City))
                        continue;
                    var rowCityLower = row.City.Trim().ToLower();
                    if (rowCityLower != cityLower && !rowCityLower.Contains(cityLower) && !cityLower.Contains(rowCityLower))
                        continue;
                }

                var key = (row.Sitter_ID, row.AvailableDate);
                if (!concreteBySitterDate.ContainsKey(key))
                    concreteBySitterDate[key] = new List<int>();
                concreteBySitterDate[key].Add(row.Slot_ID.Value);
            }

            var allTimeSlotsBulk = TimeSlotsForTest ?? _db.TimeSlots
                .Where(ts => !ts.IsDeleted && ts.StartTime.HasValue && ts.EndTime.HasValue)
                .ToList();
            var slotMapBulk = allTimeSlotsBulk.ToDictionary(ts => ts.Slot_ID, ts => new TimeInterval(ts.StartTime.Value, ts.EndTime.Value));

            // Evaluate each sitter/date
            foreach (var sitterId in sitterIds)
            {
                foreach (var date in dates)
                {
                    var dateOnly = date.Date;
                    var result = new EffectiveAvailabilityResult();

                    // Recurring governance
                    // D2 FIX (bulk path): Weekday-scoped governance — only consider rules
                    // for THIS date's weekday, not all rules in the effective range.
                    var weekdayRules = allRules
                        .Where(r => r.SitterId == sitterId
                                    && r.EffectiveStart.Date <= dateOnly
                                    && r.EffectiveEnd.Date >= dateOnly
                                    && r.Weekday == (int)date.DayOfWeek)
                        .ToList();

                    if (weekdayRules.Count > 0)
                    {
                        result.Source = AvailabilitySource.RecurringRule;

                        {
                            var mergedSlots = new HashSet<int>();
                            var mergedIntervals = new List<TimeInterval>();
                            foreach (var rule in weekdayRules)
                            {
                                if (rule.IsActive)
                                {
                                    if (!string.IsNullOrEmpty(cityLower) && !string.IsNullOrEmpty(rule.City))
                                    {
                                        var rcLower = rule.City.Trim().ToLower();
                                        if (rcLower != cityLower && !rcLower.Contains(cityLower) && !cityLower.Contains(rcLower))
                                            continue;
                                    }

                                    mergedIntervals.Add(new TimeInterval(rule.StartTime, rule.EndTime));
                                    var slots = DeriveSlots(rule, cityLower);
                                    foreach (var sid in slots)
                                        mergedSlots.Add(sid);
                                }
                            }
                            result.EffectiveSlotIds = mergedSlots.ToList();
                            result.AvailableIntervals = mergedIntervals;
                        }
                    }

                    // Concrete fallback if no recurring source
                    if (result.Source == AvailabilitySource.None)
                    {
                        if (concreteBySitterDate.TryGetValue((sitterId, dateOnly), out var slots))
                        {
                            result.Source = AvailabilitySource.Concrete;
                            result.EffectiveSlotIds = slots.Distinct().ToList();
                            var intervals = new List<TimeInterval>();
                            foreach (var sid in result.EffectiveSlotIds)
                            {
                                if (slotMapBulk.TryGetValue(sid, out var interval))
                                    intervals.Add(interval);
                            }
                            result.AvailableIntervals = intervals;
                        }
                    }

                    results.Add(result);
                }
            }

            return results;
        }

        private List<int> DeriveSlots(RecurringRuleSlotRow rule, string cityLower)
        {
            // Use injected test TimeSlots when provided; otherwise query DB
            var allTimeSlots = TimeSlotsForTest ?? _db.TimeSlots
                .Where(ts => !ts.IsDeleted && ts.StartTime.HasValue && ts.EndTime.HasValue)
                .ToList();

            var slotIds = new List<int>();
            foreach (var ts in allTimeSlots)
            {
                if (rule.StartTime <= ts.StartTime.Value && rule.EndTime >= ts.EndTime.Value)
                {
                    if (!slotIds.Contains(ts.Slot_ID))
                        slotIds.Add(ts.Slot_ID);
                }
            }

            if (!string.IsNullOrEmpty(cityLower))
            {
                if (!string.IsNullOrEmpty(rule.City))
                {
                    var rcLower = rule.City.Trim().ToLower();
                    if (rcLower != cityLower && !rcLower.Contains(cityLower) && !cityLower.Contains(rcLower))
                        return new List<int>();
                }
            }

            return slotIds;
        }

        private void EnsureSitterExists(int sitterId)
        {
            int count = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM Babysitter WHERE Sitter_ID = @p0 AND IsDeleted = 0",
                new SqlParameter("@p0", SqlDbType.Int) { Value = sitterId }).Single();
            if (count == 0)
                throw new KeyNotFoundException("Babysitter not found or inactive.");
        }

        public void Dispose()
        {
            if (_ownsContext && _db != null)
                _db.Dispose();
        }

        internal sealed class RecurringRuleSlotRow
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
            public string City { get; set; } = string.Empty;
            public double? Latitude { get; set; }
            public double? Longitude { get; set; }
            public double? RadiusKm { get; set; }
            public decimal? HourlyRate { get; set; }
        }
    }
}
