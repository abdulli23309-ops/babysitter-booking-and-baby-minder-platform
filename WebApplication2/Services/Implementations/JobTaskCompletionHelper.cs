using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.DTOs;
using WebApplication2.Enums;
using WebApplication2.Infrastructure;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    /// <summary>
    /// Workstream A: Babysitter task completion persistence against dbo.JobTaskCompletion.
    /// Includes schema-compatibility guard so un-migrated databases never crash on reads.
    /// </summary>
    public static class JobTaskCompletionHelper
    {
        public static bool HasTaskCompletionTable(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null)
                return false;

            int exists = db.Database.SqlQuery<int>(
                "SELECT CASE WHEN OBJECT_ID('dbo.JobTaskCompletion', 'U') IS NOT NULL THEN 1 ELSE 0 END").FirstOrDefault();
            return exists == 1;
        }

        public static List<JobTaskCompletionDto> LoadCompletionsForJob(BabySitterBooking_and_BabyMinderEntities db, int jobId)
        {
            if (db == null || jobId <= 0 || !HasTaskCompletionTable(db))
                return new List<JobTaskCompletionDto>();

            return db.Database.SqlQuery<JobTaskCompletionDto>(
                @"SELECT Completion_ID AS CompletionId,
                         Job_ID AS JobId,
                         Child_ID AS ChildId,
                         TaskId,
                         CompletedBySitterId,
                         CompletedAtUtc
                  FROM dbo.JobTaskCompletion
                  WHERE Job_ID = @p0 AND IsDeleted = 0
                  ORDER BY CompletedAtUtc ASC",
                jobId).ToList();
        }

        public static JobDetailsResultDto GetJobTasksForParticipant(
            BabySitterBooking_and_BabyMinderEntities db,
            IJobService jobService,
            int jobId,
            int currentUserId,
            string currentRole)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");

            bool isParent = string.Equals(currentRole, UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                            && GuardianAccessHelper.ParentCanAccessJob(db, currentUserId, job);
            bool isSitter = string.Equals(currentRole, UserRole.Sitter.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                            && job.AssignedSitter_ID == currentUserId;

            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException("Access denied: you are not authorized to view tasks for this booking.");

            return jobService.GetJobDetails(jobId);
        }

        public static JobTaskCompletionDto CompleteTask(
            BabySitterBooking_and_BabyMinderEntities db,
            int jobId,
            int childId,
            string taskId,
            int currentSitterId,
            string currentRole)
        {
            if (jobId <= 0 || childId <= 0)
                throw new ArgumentException("Job ID and Child ID must be positive integers.");
            if (string.IsNullOrWhiteSpace(taskId))
                throw new ArgumentException("TaskId is required.");
            if (!string.Equals(currentRole, UserRole.Sitter.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Only the assigned babysitter can mark tasks completed.");
            if (!HasTaskCompletionTable(db))
                throw new InvalidOperationException("Task completion storage is not enabled on the current database schema.");

            string normalizedTaskId = AssignedTaskCatalog.Normalize(new[] { taskId }).FirstOrDefault();
            if (string.IsNullOrEmpty(normalizedTaskId))
                throw new ArgumentException("Invalid task identifier.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != currentSitterId)
                throw new UnauthorizedAccessException("Access denied: only the assigned babysitter can complete tasks for this booking.");

            string status = (job.Status ?? string.Empty).Trim();
            if (!string.Equals(status, JobStatus.InProgress.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(status, "InProgress", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Tasks can only be marked completed while the session is In Progress.");
            }

            // Verify child belongs to this booking (JobChildren or legacy Job.Child_ID)
            int childInJob = db.Database.SqlQuery<int>(
                @"SELECT CASE WHEN EXISTS (
                      SELECT 1 FROM dbo.JobChildren WHERE Job_ID = @p0 AND Child_ID = @p1 AND IsDeleted = 0
                  ) OR EXISTS (
                      SELECT 1 FROM dbo.Job WHERE Job_ID = @p0 AND Child_ID = @p1 AND IsDeleted = 0
                  ) THEN 1 ELSE 0 END",
                jobId, childId).FirstOrDefault();
            if (childInJob == 0)
                throw new ArgumentException("The specified child does not belong to this booking.");

            // Verify the task is actually assigned to this child on this booking
            string rawTasks = db.Database.SqlQuery<string>(
                "SELECT AssignedTasks FROM dbo.Job WHERE Job_ID = @p0", jobId).FirstOrDefault();
            var parsed = AssignedTaskCatalog.DeserializeSmart(rawTasks);
            bool isAssignedToChild = false;
            if (parsed.TaskAllocationVersion == 2)
            {
                var entry = parsed.ChildTasks?.FirstOrDefault(c => c.ChildId == childId);
                isAssignedToChild = entry?.Tasks != null && entry.Tasks.Contains(normalizedTaskId, StringComparer.OrdinalIgnoreCase);
            }
            else if (parsed.TaskAllocationVersion == 1)
            {
                isAssignedToChild = parsed.AllTasksFlat != null && parsed.AllTasksFlat.Contains(normalizedTaskId, StringComparer.OrdinalIgnoreCase);
            }

            if (!isAssignedToChild)
                throw new InvalidOperationException("This task is not assigned to the specified child for this booking.");

            try
            {
                int newId = db.Database.SqlQuery<int>(
                    @"INSERT INTO dbo.JobTaskCompletion (Job_ID, Child_ID, TaskId, CompletedBySitterId, CompletedAtUtc, IsDeleted)
                      VALUES (@p0, @p1, @p2, @p3, SYSUTCDATETIME(), 0);
                      SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    new SqlParameter("@p0", SqlDbType.Int) { Value = jobId },
                    new SqlParameter("@p1", SqlDbType.Int) { Value = childId },
                    new SqlParameter("@p2", SqlDbType.NVarChar, 64) { Value = normalizedTaskId },
                    new SqlParameter("@p3", SqlDbType.Int) { Value = currentSitterId }).Single();

                return db.Database.SqlQuery<JobTaskCompletionDto>(
                    @"SELECT Completion_ID AS CompletionId,
                             Job_ID AS JobId,
                             Child_ID AS ChildId,
                             TaskId,
                             CompletedBySitterId,
                             CompletedAtUtc
                      FROM dbo.JobTaskCompletion
                      WHERE Completion_ID = @p0",
                    newId).FirstOrDefault();
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                throw new InvalidOperationException("This task has already been marked completed.");
            }
        }
    }
}
