using System;
using System.Collections.Generic;
using WebApplication2.Enums;

namespace WebApplication2.Services.Interfaces
{
    /// <summary>
    /// Context-bound booking consistency operations.
    /// All methods operate on the caller's EF6 DbContext/transaction.
    /// The helper never starts, commits, rolls back, or disposes the context.
    /// </summary>
    public interface IBookingConsistency
    {
        /// <summary>
        /// Acquires an exclusive, transaction-owned application lock on
        /// 'SitterBooking:{sitterId}'. Released automatically on Commit or Rollback.
        /// </summary>
        int AcquireSitterBookingLock(int sitterId);

        /// <summary>
        /// Validates availability for a single-day booking on a single date.
        /// Checks concrete availability, recurring-rule coverage (when enabled),
        /// and existing booking conflicts on the requested date/slots.
        /// Throws if unavailable or conflicted.
        /// </summary>
        void ValidateSingleDayAvailability(
            int sitterId, DateTime jobDate, TimeSpan startTime, TimeSpan endTime, List<int> requiredSlotIds, string city = null, int? excludeJobId = null);

        /// <summary>
        /// Validates an already-created job using its persisted time slots. This
        /// is used at assignment time, rather than trusting availability that was
        /// checked when the booking was created.
        /// <paramref name="excludeJobId"/> excludes a job from conflict checks only.
        /// <paramref name="geoSourceJobId"/> identifies the existing dbo.Job row whose
        /// persisted Latitude/Longitude are checked against the sitter's authoritative
        /// work-area radius (skipping strict city substring filtering when valid
        /// coordinates exist; falling back to <paramref name="city"/> when both are NULL).
        /// </summary>
        void ValidateJobAvailability(int sitterId, DateTime? jobDate, List<int> requiredSlotIds, string city = null, int? excludeJobId = null, int? geoSourceJobId = null);

        /// <summary>
        /// Checks for a pre-existing assignment conflict for a sitter on a specific date/slots.
        /// </summary>
        bool HasConflict(int sitterId, DateTime? jobDate, List<int> requiredSlotIds);

        /// <summary>
        /// Checks for a pre-existing assignment conflict for a sitter on a specific date/slots, optionally excluding a job ID.
        /// </summary>
        bool HasConflict(int sitterId, DateTime? jobDate, List<int> requiredSlotIds, int? excludeJobId);

        /// <summary>
        /// Finds the first OPEN sibling date of a series where sitter already has an
        /// Assigned/InProgress/SitterArrived booking overlapping the sibling's time slots.
        /// </summary>
        string FindSeriesConflictDate(int sitterId, int seriesId, int excludeJobId);

        /// <summary>
        /// Validates availability and conflicts for every occurrence date in a recurring series.
        /// </summary>
        void ValidateSeriesAvailability(
            int sitterId, DateTime seriesStart, DateTime seriesEnd,
            List<DateTime> occurrenceDates, TimeSpan startTime, TimeSpan endTime, List<int> requiredSlotIds, string city = null);
    }
}
