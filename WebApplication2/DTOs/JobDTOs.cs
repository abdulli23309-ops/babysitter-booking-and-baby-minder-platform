using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;

namespace WebApplication2.DTOs
{
    public class SitterDTO
    {
        public int Sitter_ID { get; set; }
        public string FullName { get; set; }
        public decimal HourlyRate { get; set; }
        public int ExperienceYears { get; set; }
        public string PictureAddress { get; set; }
        public decimal Rating { get; set; }
        public string EmailAddress { get; set; }
        public string PhoneNumber { get; set; }
        public DateTime? DOB { get; set; }
        public int? Age { get; set; }
        public string Gender { get; set; }
        public int? PreferredChildMinAgeYears { get; set; }
        public int? PreferredChildMaxAgeYears { get; set; }
        public string PreferredChildGender { get; set; }
        public bool AcceptsMultipleChildren { get; set; }
        public int? MaxChildrenPerBooking { get; set; }
        public string AvailabilityStatus { get; set; }
        public bool IsBlockedByParent { get; set; }
        public string City { get; set; }
        public string Message { get; set; }
        public double? DistanceKm { get; set; }
        public DateTime? SitterLockedUntil { get; set; }
        /// <summary>
        /// True when the sitter matches availability but has an existing booking
        /// conflict for one or more requested occurrences. UI should render as
        /// disabled/unselectable. No private booking details are exposed.
        /// </summary>
        public bool IsCommitted { get; set; }
        public int AvailableCount { get; set; }
        public int BookedCount { get; set; }
        public int UnavailableCount { get; set; }
        public int TotalRequestedCount { get; set; }
        public int AvailableDateCount { get; set; }
        public int TotalRequestedDateCount { get; set; }
        public string AvailabilitySummary { get; set; }
        public List<DateSlotAvailabilityDto> AvailabilityBreakdown { get; set; } = new List<DateSlotAvailabilityDto>();
    }

    public class RecommendationQueryDto
    {
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public string StartDate { get; set; }
        public string EndDate { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public int? MinAge { get; set; }
        public int? MaxAge { get; set; }
        public string PreferredGender { get; set; }
        public int? Limit { get; set; }
    }

    public class RecommendedSitterDto : SitterDTO
    {
        public int ReviewsCount { get; set; }
        public double RecommendationScore { get; set; }
        public bool IsFavorite { get; set; }
        public int CompletedBookingsWithParent { get; set; }
        public bool HasAvailability { get; set; }
        public List<string> MatchReasons { get; set; } = new List<string>();
    }

    public class DateSlotAvailabilityDto
    {
        public string Date { get; set; }
        public int SlotId { get; set; }
        public string StartTime { get; set; }
        public string EndTime { get; set; }
        public string Label { get; set; }
        public string Status { get; set; }
    }

    public class BidDTO
    {
        public int Bid_ID { get; set; }
        public decimal ProposedPrice { get; set; }
        public string BidStatus { get; set; }
        public SitterDTO Babysitter { get; set; }
    }

    public class JobDTO
    {
        public int Job_ID { get; set; }
        public string Title { get; set; }
        public string Status { get; set; }
        public DateTime? JobDate { get; set; }
        public List<BidDTO> Bids { get; set; }
    }
    public class JobStatusUpdateDto
    {
        public string Status { get; set; }
    }

    /// <summary>
    /// A strongly-typed (non-dynamic) representation of a matched job returned to a sitter.
    /// </summary>
    public class MatchingJobDto
    {
        public int? Job_ID { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public DateTime? JobDate { get; set; }
        public string City { get; set; }
        public decimal? Payment { get; set; }
        public string Status { get; set; }
        public List<int?> RequiredSlotIds { get; set; }
        public string ParentName { get; set; }
        public string ParentPhone { get; set; }
        public string ChildName { get; set; }
    }

    public class OpenJobListItemDto
    {
        public int Job_ID { get; set; }
        public string Title { get; set; }
        public string Status { get; set; }
        public DateTime? JobDate { get; set; }
        public string City { get; set; }
        public decimal? Payment { get; set; }
        public string ParentAddress { get; set; }
        public string ParentPic { get; set; }
        public string ParentName { get; set; }
        public string ParentPhone { get; set; }
        public List<int?> SlotIds { get; set; }
        public decimal Rating { get; set; }
    }

    public class JobChildDTO
    {
        public int Child_ID { get; set; }
        public string ChildName { get; set; }
        public DateTime? DOB { get; set; }
        public int? ChildAge { get; set; }
        public string Gender { get; set; }
        public string PictureAddress { get; set; }
        public string SpecialRequirements { get; set; }

        // Phase 2A — Tasks assigned specifically to this child (empty if legacy or none)
        public List<string> AssignedTasks { get; set; } = new List<string>();
    }

    public class JobDetailsResultDto
    {
        public int Job_ID { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public DateTime? JobDate { get; set; }
        public string Status { get; set; }
        public string City { get; set; }
        public decimal? Payment { get; set; }
        public List<int?> SlotIds { get; set; }
        public List<ParentJobSlotTimeDto> SlotTimes { get; set; }
        public string ParentName { get; set; }
        public string ParentAddress { get; set; }
        public string ParentPic { get; set; }
        public decimal ParentRating { get; set; }
        public string ChildName { get; set; }
        public int ChildAge { get; set; }
        public string Gender { get; set; }
        public string PictureAddress { get; set; }
        public List<JobChildDTO> Children { get; set; }
        public int? AssignedSitter_ID { get; set; }
        public int? Parent_ID { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }

        // Phase 2A — Explicit task allocation version discriminator
        // 0 = None (zero tasks / historical NULL / noncanonical empty / rejected)
        // 1 = Legacy Flat Array (booking-level tasks)
        // 2 = Version 2 Child-Specific Allocation
        public int TaskAllocationVersion { get; set; }

        // Phase 2A — Strongly-typed child-task allocations (empty if legacy or none)
        public List<ChildTaskAssignmentDto> ChildTasks { get; set; } = new List<ChildTaskAssignmentDto>();

        // Phase 10.0 — server-authoritative task allocation for this job, as
        // stable ids chosen by the parent at booking time. Always a list:
        // historical jobs (AssignedTasks NULL) return []. Both the parent and
        // the babysitter active-job screens read this same field.
        public List<string> AssignedTasks { get; set; } = new List<string>();

        // Workflow redesign: the timer on active-job screens is driven by
        // this timestamp (set when the parent confirms the session start).
        public DateTime? SessionStartedAt { get; set; }
        public DateTime? SessionEndedAt { get; set; }

        public int? JobSeries_ID { get; set; }
        public int? SeriesOccurrenceIndex { get; set; }
        public int? SeriesTotalCount { get; set; }      // sibling jobs with same series
        public decimal? SeriesTotalPayment { get; set; }
        // Phase 8c: sum of Payment across COMPLETED siblings in this
        // series. Grows as days complete. Used to show "Earned so far:
        // PKR X of PKR Y" on the Job Summary / BookingStatus screens.
        public decimal? SeriesEarnedSoFar { get; set; }
        public DateTime? SeriesStartDate { get; set; }
        public DateTime? SeriesEndDate { get; set; }
        public string[] SeriesDays { get; set; }

        // Workstream C: Booking time extensions (accepted minutes + effective end time)
        public int ExtendedMinutes { get; set; }
        public string EffectiveEndTime { get; set; }
        public JobExtensionRequestDto PendingExtension { get; set; }
        public JobExtensionRequestDto LatestExtension { get; set; }

        // Workstream A (Phase 3): Babysitter task completions
        public List<JobTaskCompletionDto> TaskCompletions { get; set; } = new List<JobTaskCompletionDto>();

        // Phase 5C (D12): Deduplicated genuine cry incident counts scoped to this job
        public int CryCount { get; set; }
        public List<ChildCryCountDto> ChildCryCounts { get; set; } = new List<ChildCryCountDto>();
    }

    public class ChildCryCountDto
    {
        public int ChildId { get; set; }
        public string ChildName { get; set; }
        public int CryCount { get; set; }
    }

    public class SitterAssignedJobDto
    {
        public int Job_ID { get; set; }
        public string Title { get; set; }
        public DateTime? JobDate { get; set; }
        public string Status { get; set; }
        public decimal? Payment { get; set; }
        public string City { get; set; }
        public string ChildName { get; set; }
        public int ChildAge { get; set; }
        public string ParentName { get; set; }
        public string ParentPhone { get; set; }
        public string ParentAddress { get; set; }
        public string ParentPic { get; set; }
        public decimal ParentRating { get; set; }
        public List<ParentJobSlotTimeDto> SlotTimes { get; set; }

        // Phase 6 multi-child: full child list per job (populated by
        // GetJobChildren after the DTO list is materialised).
        public List<JobChildDTO> Children { get; set; }

        // Workflow redesign: the sitter's live-session timer is driven by
        // these timestamps (set when the parent confirms the session start/end).
        public DateTime? SessionStartedAt { get; set; }
        public DateTime? SessionEndedAt { get; set; }

        public int? JobSeries_ID { get; set; }
        public int? SeriesOccurrenceIndex { get; set; }
        public int? SeriesTotalCount { get; set; }      // sibling jobs with same series
        public decimal? SeriesTotalPayment { get; set; }
    }

    public class ActiveJobResultDto
    {
        public int Job_ID { get; set; }
        public int jobId { get; set; }
        public int? Parent_ID { get; set; }
        public int? parentId { get; set; }
        public int? Child_ID { get; set; }
        public int? childId { get; set; }
        public string Title { get; set; }
        public string Description { get; set; }
        public DateTime? JobDate { get; set; }
        public string Status { get; set; }
        public decimal? Payment { get; set; }
        public string City { get; set; }
        public string ParentName { get; set; }
        public string parentName { get; set; }
        public string ParentAddress { get; set; }
        public string ParentPhone { get; set; }
        public string ParentPic { get; set; }
        public decimal ParentRating { get; set; }
        public string ChildName { get; set; }
        public string childName { get; set; }
        public int ChildAge { get; set; }
        public string Gender { get; set; }
        public string PictureAddress { get; set; }
        public int? AssignedSitter_ID { get; set; }
        public int? sitterId { get; set; }
        public string SitterName { get; set; }
        public string SitterPicture { get; set; }
        public string SitterPhone { get; set; }
        public decimal SitterRating { get; set; }
        public List<ParentJobSlotTimeDto> SlotTimes { get; set; }
        public List<int?> SlotIds { get; set; }
        public int ExtendedMinutes { get; set; }
        public string EffectiveEndTime { get; set; }
        public JobExtensionRequestDto PendingExtension { get; set; }
        public int CryCount { get; set; }
        public List<ChildCryCountDto> ChildCryCounts { get; set; } = new List<ChildCryCountDto>();
    }

    public class RequestJobExtensionDto
    {
        public int AdditionalMinutes { get; set; }
    }

    public class RejectJobExtensionDto
    {
        public string Reason { get; set; }
    }

    public class JobExtensionRequestDto
    {
        public int ExtensionId { get; set; }
        public int JobId { get; set; }
        public int RequestedByParentId { get; set; }
        public int SitterId { get; set; }
        public int AdditionalMinutes { get; set; }
        public DateTime PreviousEndAt { get; set; }
        public DateTime ProposedEndAt { get; set; }
        public string Status { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? RespondedAtUtc { get; set; }
        public string RejectionReason { get; set; }
    }

    public class CompleteJobTaskDto
    {
        public int ChildId { get; set; }
        public string TaskId { get; set; }
    }

    public class JobTaskCompletionDto
    {
        public int CompletionId { get; set; }
        public int JobId { get; set; }
        public int ChildId { get; set; }
        public string TaskId { get; set; }
        public int CompletedBySitterId { get; set; }
        public DateTime CompletedAtUtc { get; set; }
    }

    public class JobStatusUpdateResultDto
    {
        public string Message { get; set; }
        public int JobId { get; set; }
        public string Status { get; set; }
        public int? AssignedSitterId { get; set; }
        public int? ParentId { get; set; }
    }

    public class ParentJobItemDto
    {
        public int Job_ID { get; set; }
        public int? Parent_ID { get; set; }
        public string Title { get; set; }
        public DateTime? JobDate { get; set; }
        public string Status { get; set; }
        public string City { get; set; }
        // Phase 8J: geo coords live on the Job table but are managed outside the
        // EDMX (docs\database\add_geo_columns.sql), so they are read via raw SQL.
        // Without these the parent BookingStatus "Find Replacement" CTA cannot
        // prefill the search map or run a radius-filtered search — it wrote
        // null and the map fell back to a hardcoded Islamabad centre.
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public decimal? Payment { get; set; }
        public int? AssignedSitter_ID { get; set; }
        public string ChildName { get; set; }
        public string SitterName { get; set; }
        public string SitterPhone { get; set; }
        public string SitterPicture { get; set; }
        public List<ParentJobSlotTimeDto> SlotTimes { get; set; }
        public List<JobChildDTO> Children { get; set; }

        // Workflow redesign: the parent's review screen derives the real
        // session duration from these timestamps (set by the backend at the
        // Assigned -> In Progress / In Progress -> Completed transitions).
        public DateTime? SessionStartedAt { get; set; }
        public DateTime? SessionEndedAt { get; set; }

        // Series fields
        public int? JobSeries_ID { get; set; }
        public int? SeriesOccurrenceIndex { get; set; }
        public int? SeriesTotalCount { get; set; }      // sibling jobs with same series
        public decimal? SeriesTotalPayment { get; set; }
        // Phase 8c: sum of Payment across COMPLETED siblings in this
        // series. Grows as days complete. Used to show "Earned so far:
        // PKR X of PKR Y" on the Job Summary / BookingStatus screens.
        public decimal? SeriesEarnedSoFar { get; set; }
        public DateTime? SeriesStartDate { get; set; }
        public DateTime? SeriesEndDate { get; set; }
        public string[] SeriesDays { get; set; }

        // Workstream C: Booking time extensions (accepted minutes + effective end time)
        public int ExtendedMinutes { get; set; }
        public string EffectiveEndTime { get; set; }
        public JobExtensionRequestDto PendingExtension { get; set; }
        public JobExtensionRequestDto LatestExtension { get; set; }

        // Workstream A (Phase 3): Babysitter task completions
        public List<JobTaskCompletionDto> TaskCompletions { get; set; } = new List<JobTaskCompletionDto>();

        // Phase 5C (D12): Deduplicated genuine cry incident counts scoped to this job
        public int CryCount { get; set; }
        public List<ChildCryCountDto> ChildCryCounts { get; set; } = new List<ChildCryCountDto>();
    }

    /// <summary>
    /// Phase 8D: one day of a series, for the parent BookingStatus and sitter
    /// CompletedJobDetails pagination bars. Deliberately minimal — this list
    /// only drives the "Day X of N" bar, not a full detail screen.
    /// </summary>
    public class SeriesSiblingDto
    {
        public int Job_ID { get; set; }
        public int? JobSeries_ID { get; set; }
        public int? SeriesOccurrenceIndex { get; set; }
        public DateTime? JobDate { get; set; }
        public string Status { get; set; }
        public int? AssignedSitter_ID { get; set; }
        public int? Parent_ID { get; set; }
        public DateTime? SessionStartedAt { get; set; }
        public DateTime? SessionEndedAt { get; set; }
        public decimal? Payment { get; set; }
    }
}