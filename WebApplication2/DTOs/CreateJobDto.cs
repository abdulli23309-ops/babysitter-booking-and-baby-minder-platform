using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;

namespace WebApplication2.DTOs
{
    public class ChildTaskAssignmentDto
    {
        public int ChildId { get; set; }
        public List<string> Tasks { get; set; } = new List<string>();
    }

    public class CreateJobDto
    {
                public int ParentId { get; set; }
        public int SitterId { get; set; }
        public int ChildId { get; set; }
        public string City { get; set; }
        public DateTime StartDate { get; set; }   // the job date (same as search start date for one-day)
        public string StartTime { get; set; }     // "HH:mm"
        public string EndTime { get; set; }

        // Geo-matching fields (persisted via raw SQL — not part of the EDMX)
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }

        // Workstream A: Optional eligibility preferences validated on booking creation
        public int? MinAge { get; set; }
        public int? MaxAge { get; set; }
        public string PreferredGender { get; set; }

        // When true, AllChildIds are processed (one Job per child) instead of just ChildId
        public bool IsForAllChildren { get; set; }

        // List of child IDs to book for when IsForAllChildren = true
        public List<int> AllChildIds { get; set; } = new List<int>();

        public string AvailabilityType { get; set; }     // 'One Day' | 'Repeat Days'
        public string EndDate { get; set; }              // 'YYYY-MM-DD' (only for series)
        public List<string> SelectedDays { get; set; }   // ['Mon','Tue',...]

        // Partial / independent-slot booking: explicit per-date slot selections.
        public List<SelectedOccurrenceDto> SelectedOccurrences { get; set; }
        public List<int> SlotIds { get; set; }

        // Phase 2A — Authoritative child-specific task allocation.
        // When non-null, this is the exclusive source of truth for task allocation.
        public List<ChildTaskAssignmentDto> ChildTasks { get; set; }

        // Phase 10.0 — "Today's Required Tasks": stable ids chosen by the parent
        // at booking time (e.g. ["bottle-feeding","diaper-change"]). Validated
        // server-side against AssignedTaskCatalog before persistence. Optional:
        // absent/null/empty means the booking requests zero tasks. Used ONLY when
        // ChildTasks is null.
        public List<string> AssignedTasks { get; set; }

        // Phase 1A - idempotency key for SERIES creation. One GUID per logical
        // booking-modal submission; reused by the client across retries so a
        // duplicate/concurrent request replays the original series instead of
        // creating a second one. Optional for API compatibility; single-day
        // bookings do not use it.
        public string ClientRequestId { get; set; }
    }

    public class CreateJobResult
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public int JobId { get; set; }
        public int? JobSeries_ID { get; set; }
        public int SeriesCount { get; set; }   // how many jobs were created

        // Phase 1A - true when this response replays a previously COMMITTED
        // series for the same ClientRequestId (no new rows were created).
        public bool IdempotentReplay { get; set; }

        // Phase 3G - true when the server could not create a recurring series
        // because the dbo.JobSeries schema is absent. The client should downgrade
        // to a single-day booking instead of retrying the series.
        public bool PreferSingleDay { get; set; }
    }

    public class ParentJobSlotTimeDto
    {
        public TimeSpan? StartTime { get; set; }
        public TimeSpan? EndTime { get; set; }
    }

    public class SelectedOccurrenceDto
    {
        public DateTime Date { get; set; }
        public List<int> SlotIds { get; set; } = new List<int>();
    }

    public class CancelSelectedJobsDto
    {
        public List<int> JobIds { get; set; } = new List<int>();
        public string Reason { get; set; }
    }

    /// <summary>
    /// Request to upsert (add/replace) tasks for a specific child on an active job.
    /// </summary>
    public class UpdateChildTasksDto
    {
        public int ChildId { get; set; }
        public List<string> Tasks { get; set; } = new List<string>();
    }

    public class TerminateSeriesDto
    {
        public string Scope { get; set; }   // 'future' | 'all'
    }
}
