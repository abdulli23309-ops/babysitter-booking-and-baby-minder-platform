using System.Collections.Generic;
using System.Threading.Tasks;
using WebApplication2.DTOs;

namespace WebApplication2.Services.Interfaces
{
    public interface IJobService
    {
        CreateJobResult CreateJobForSitter(CreateJobDto dto);
        ParentJobItemDto GetJobById(int jobId);
        IEnumerable<ParentJobItemDto> GetParentJobs(int parentId);
        IEnumerable<OpenJobListItemDto> GetOpenJobs(string city = null);
        JobDetailsResultDto GetJobDetails(int jobId);
        int ConfirmJobsBulk(int sitterId, List<int> jobIds);
        void ConfirmJob(int jobId, int sitterId);
        JobStatusUpdateResultDto UpdateJobStatus(int jobId, string requestedStatus, string currentRole, int currentUserId);
        IEnumerable<SitterAssignedJobDto> GetSitterJobs(int sitterId);
        ActiveJobResultDto GetActiveJob(string currentRole, int currentUserId, int? requestedBabysitterId);
        (string Message, int Count) TerminateSeries(int jobId, string scope, string currentRole, int currentUserId);

        /// <summary>
        /// Phase 8D — sitter declines a single assigned day of a series.
        /// Requires: Sitter role, that sitter is the assigned one, the day is
        /// still Assigned/Confirmed, and at least 3 hours of notice remain.
        /// Capped at 3 declines per series per sitter. Releases the day back to
        /// Open and notifies both parties.
        /// </summary>
        Task<(bool Success, string Message)> DeclineDayAsync(
            int jobId, int sitterId, string currentRole);

        /// <summary>
        /// Phase 8D — every day of a series, for the pagination sibling list.
        /// Returns null when the caller is not a participant in the series
        /// (neither the owning parent nor an assigned/invited sitter), so the
        /// controller can return 403 rather than leak arbitrary series.
        /// </summary>
        IEnumerable<SeriesSiblingDto> GetSeriesJobs(int seriesId, int currentUserId, string currentRole);

        (string Message, int CancelledCount) CancelSelectedPendingJobs(CancelSelectedJobsDto dto, int currentParentId);

        /// <summary>
        /// Reads the current task allocation for a job the parent owns.
        /// </summary>
        JobDetailsResultDto GetJobTasks(int jobId, int parentId);

        /// <summary>
        /// Surgically updates the task allocation for one child on an active job.
        /// Reads current JSON, modifies only the affected child's entry, and
        /// re-serializes. Never touches another child's tasks and never loses
        /// the V1/V2 discriminator. Returns the updated JobDetailsResultDto.
        /// </summary>
        JobDetailsResultDto UpdateChildTasks(int jobId, int parentId, int childId, IEnumerable<string> requestedTasks);

        /// <summary>
        /// Removes all tasks for a specific child on an active job by clearing
        /// that child's task list (surgically — other children are untouched).
        /// Returns the updated JobDetailsResultDto.
        /// </summary>
        JobDetailsResultDto RemoveChildTasks(int jobId, int parentId, int childId);

        /// <summary>
        /// Returns true if the given parent is the job owner or an active
        /// ChildGuardian for any child in the booking.
        /// </summary>
        bool CanParentAccessJob(int jobId, int parentId);

        // Workstream C: Controlled booking time extensions
        List<JobExtensionRequestDto> GetJobExtensions(int jobId, int currentUserId, string currentRole);
        JobExtensionRequestDto RequestJobExtension(int jobId, int additionalMinutes, int currentUserId, string currentRole);
        JobExtensionRequestDto AcceptJobExtension(int jobId, int extensionId, int currentUserId, string currentRole);
        JobExtensionRequestDto RejectJobExtension(int jobId, int extensionId, string reason, int currentUserId, string currentRole);

        // Workstream A (Phase 3): Babysitter task completion
        JobDetailsResultDto GetJobTasksForParticipant(int jobId, int currentUserId, string currentRole);
        JobTaskCompletionDto CompleteJobTask(int jobId, int childId, string taskId, int currentSitterId, string currentRole);
    }
}
