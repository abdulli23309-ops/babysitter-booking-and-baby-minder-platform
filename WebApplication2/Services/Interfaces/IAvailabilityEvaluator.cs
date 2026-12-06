using System;
using System.Collections.Generic;
using System.Linq;
using WebApplication2.DTOs;

namespace WebApplication2.Services.Interfaces
{
    /// <summary>
    /// Represents a half-open time interval [Start, End).
    /// </summary>
    public struct TimeInterval
    {
        public TimeSpan Start { get; set; }
        public TimeSpan End { get; set; }

        public TimeInterval(TimeSpan start, TimeSpan end)
        {
            Start = start;
            End = end;
        }

        public override string ToString() => $"{Start:hh\\:mm}-{End:hh\\:mm}";
    }

    /// <summary>
    /// Helper for validating continuous time interval coverage.
    /// </summary>
    public static class TimeIntervalHelper
    {
        /// <summary>
        /// Validates that the provided intervals provide complete continuous coverage
        /// of the entire requested half-open interval [requestedStart, requestedEnd).
        /// Rejects if there are any gaps, if requested start is not covered, or if
        /// coverage terminates before requested end.
        /// </summary>
        public static bool HasContinuousCoverage(
            IEnumerable<TimeInterval> intervals,
            TimeSpan requestedStart,
            TimeSpan requestedEnd)
        {
            if (requestedEnd <= requestedStart || intervals == null)
                return false;

            // Restrict consideration to intervals that can contribute to the requested range
            // and sort them by start time ascending, then end time descending.
            var contributing = intervals
                .Where(i => i.End > requestedStart && i.Start < requestedEnd && i.End > i.Start)
                .OrderBy(i => i.Start)
                .ThenByDescending(i => i.End)
                .ToList();

            if (!contributing.Any())
                return false;

            var cursor = requestedStart;
            foreach (var interval in contributing)
            {
                // Reject immediately when the next interval begins after the cursor (uncovered gap)
                if (interval.Start > cursor)
                    return false;

                // Extend the cursor only when interval extends beyond current cursor
                if (interval.End > cursor)
                    cursor = interval.End;

                // Succeed as soon as cursor reaches or exceeds requested end
                if (cursor >= requestedEnd)
                    return true;
            }

            return cursor >= requestedEnd;
        }
    }

    /// <summary>
    /// Source of availability that governs a specific (sitter, date) pair.
    /// </summary>
    public enum AvailabilitySource
    {
        /// <summary>No availability found for the date.</summary>
        None = 0,

        /// <summary>Concrete SitterAvailability row(s) govern the date.</summary>
        Concrete = 1,

        /// <summary>Active recurring rule(s) govern the date; concrete rows ignored.</summary>
        RecurringRule = 2,

        /// <summary>Reserved for Stage 2 (explicit date exceptions).</summary>
        Exception = 3
    }

    /// <summary>
    /// Result of evaluating effective availability for a sitter on a specific date.
    /// </summary>
    public class EffectiveAvailabilityResult
    {
        public EffectiveAvailabilityResult()
        {
            EffectiveSlotIds = new List<int>();
            AvailableIntervals = new List<TimeInterval>();
        }

        /// <summary>Slot IDs available on this date.</summary>
        public List<int> EffectiveSlotIds { get; set; }

        /// <summary>Time intervals available on this date.</summary>
        public List<TimeInterval> AvailableIntervals { get; set; }

        /// <summary>Which availability source governs the date.</summary>
        public AvailabilitySource Source { get; set; } = AvailabilitySource.None;

        /// <summary>City from the governing source (null when unavailable).</summary>
        public string EffectiveCity { get; set; }

        /// <summary>Latitude from the governing source (null when unavailable).</summary>
        public double? EffectiveLatitude { get; set; }

        /// <summary>Longitude from the governing source (null when unavailable).</summary>
        public double? EffectiveLongitude { get; set; }

        /// <summary>RadiusKm from the governing source (null when unavailable).</summary>
        public double? EffectiveRadiusKm { get; set; }

        /// <summary>HourlyRate from the governing source (null when unavailable).</summary>
        public decimal? EffectiveHourlyRate { get; set; }

        /// <summary>True when an explicit full-day block governs the date (Stage 2).</summary>
        public bool IsExplicitlyBlocked { get; set; }

        /// <summary>True when a recurring rule governs the date.</summary>
        public bool IsRecurringGoverned => Source == AvailabilitySource.RecurringRule;

        /// <summary>
        /// Validates that the available intervals on this date provide complete continuous coverage
        /// for the requested half-open interval [requestedStart, requestedEnd).
        /// </summary>
        public bool HasContinuousCoverage(TimeSpan requestedStart, TimeSpan requestedEnd)
        {
            return TimeIntervalHelper.HasContinuousCoverage(AvailableIntervals, requestedStart, requestedEnd);
        }
    }

    /// <summary>
    /// Shared availability evaluation contract used by search and booking validation.
    /// Encapsulates precedence: recurring rule > concrete availability > unavailable.
    /// When EnableRecurringRules is false, recurring rules are not consulted and
    /// behavior is identical to the current concrete-only path.
    /// </summary>
    public interface IAvailabilityEvaluator
    {
        /// <summary>
        /// Returns the effective available slot IDs for a sitter on a specific date.
        /// </summary>
        /// <param name="sitterId">The sitter ID.</param>
        /// <param name="date">The date to evaluate (local calendar date).</param>
        /// <param name="city">Optional city filter. When null or empty, no city filter is applied.</param>
        /// <returns>Effective slot IDs, governing source, and associated geo/rate.</returns>
        EffectiveAvailabilityResult GetEffectiveSlots(int sitterId, DateTime date, string city = null);

        /// <summary>
        /// Batch evaluation: evaluates effective availability for multiple sitters and dates
        /// in batched queries. Results are ordered: for each sitterId, for each date.
        /// </summary>
        /// <param name="sitterIds">Sitter IDs to evaluate.</param>
        /// <param name="dates">Dates to evaluate.</param>
        /// <param name="city">Optional city filter.</param>
        /// <returns>Results ordered by sitter then date.</returns>
        List<EffectiveAvailabilityResult> GetEffectiveSlotsBulk(int[] sitterIds, DateTime[] dates, string city = null);
    }
}