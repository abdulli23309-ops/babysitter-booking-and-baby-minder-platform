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
    /// Workstream C: Controlled booking time-extension workflow.
    /// Operates against dbo.JobExtensionRequest (additive table outside Model1.edmx).
    /// </summary>
    public static class JobExtensionHelper
    {
        private const int MinExtensionMinutes = 15;
        private const int MaxExtensionMinutes = 240;

        public static bool HasExtensionTable(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null)
                return false;

            int exists = db.Database.SqlQuery<int>(
                "SELECT CASE WHEN OBJECT_ID('dbo.JobExtensionRequest', 'U') IS NOT NULL THEN 1 ELSE 0 END").FirstOrDefault();
            return exists == 1;
        }

        public static List<JobExtensionRequestDto> GetExtensionsForJob(
            BabySitterBooking_and_BabyMinderEntities db,
            int jobId,
            int currentUserId,
            string currentRole)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");

            bool isAuthorized =
                (string.Equals(currentRole, UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                 && GuardianAccessHelper.ParentCanAccessJob(db, currentUserId, job))
                || (string.Equals(currentRole, UserRole.Sitter.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                    && job.AssignedSitter_ID == currentUserId);

            if (!isAuthorized)
                throw new UnauthorizedAccessException("Access denied: you are not authorized to view extensions for this job.");

            return LoadExtensionRows(db, jobId);
        }

        public static int GetAcceptedExtensionMinutes(BabySitterBooking_and_BabyMinderEntities db, int jobId)
        {
            if (db == null || jobId <= 0 || !HasExtensionTable(db))
                return 0;

            return db.Database.SqlQuery<int>(
                "SELECT ISNULL(SUM(AdditionalMinutes), 0) FROM dbo.JobExtensionRequest " +
                "WHERE Job_ID = @p0 AND Status = 'Accepted' AND IsDeleted = 0",
                jobId).FirstOrDefault();
        }

        public static List<JobExtensionRequestDto> LoadExtensionRows(BabySitterBooking_and_BabyMinderEntities db, int jobId)
        {
            if (db == null || jobId <= 0 || !HasExtensionTable(db))
                return new List<JobExtensionRequestDto>();

            return db.Database.SqlQuery<JobExtensionRequestDto>(
                @"SELECT Extension_ID AS ExtensionId,
                         Job_ID AS JobId,
                         RequestedByParentId,
                         Sitter_ID AS SitterId,
                         AdditionalMinutes,
                         PreviousEndAt,
                         ProposedEndAt,
                         Status,
                         CreatedAtUtc,
                         RespondedAtUtc,
                         RejectionReason
                  FROM dbo.JobExtensionRequest
                  WHERE Job_ID = @p0 AND IsDeleted = 0
                  ORDER BY Extension_ID DESC",
                jobId).ToList();
        }

        public static JobExtensionRequestDto RequestExtension(
            BabySitterBooking_and_BabyMinderEntities db,
            INotificationService notifications,
            int jobId,
            int additionalMinutes,
            int currentUserId,
            string currentRole)
        {
            if (jobId <= 0)
                throw new ArgumentException("Job ID must be a positive integer.");
            if (!string.Equals(currentRole, UserRole.Parent.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Only an authorized parent can request a booking extension.");
            if (additionalMinutes < MinExtensionMinutes || additionalMinutes > MaxExtensionMinutes)
                throw new ArgumentException($"AdditionalMinutes must be between {MinExtensionMinutes} and {MaxExtensionMinutes}.");
            if (!HasExtensionTable(db))
                throw new InvalidOperationException("Booking time extensions are not enabled on the current database schema.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");
            if (!GuardianAccessHelper.ParentCanAccessJob(db, currentUserId, job))
                throw new UnauthorizedAccessException("Access denied: you are not authorized to extend this booking.");

            EnsureJobEligibleForExtension(job);

            int sitterId = job.AssignedSitter_ID.Value;
            using (var tx = db.Database.BeginTransaction())
            {
                AcquireAppLock(db, $"JobExt:{jobId}");

                var existingPending = db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM dbo.JobExtensionRequest WITH (UPDLOCK, HOLDLOCK) " +
                    "WHERE Job_ID = @p0 AND Status = 'Pending' AND IsDeleted = 0",
                    jobId).FirstOrDefault();
                if (existingPending > 0)
                    throw new InvalidOperationException("A time-extension request is already pending for this booking.");

                DateTime currentEnd = ComputeEffectiveEndAt(db, job);
                DateTime proposedEnd = currentEnd.AddMinutes(additionalMinutes);
                if (proposedEnd.Date != job.JobDate.Date && proposedEnd > job.JobDate.Date.AddDays(1).AddMinutes(-1))
                    throw new InvalidOperationException("Booking extensions cannot cross past 23:59 on the booking date.");

                ValidateSitterAvailableForWindow(db, sitterId, job.Job_ID, job.JobDate, currentEnd, proposedEnd);

                int newId = db.Database.SqlQuery<int>(
                    @"INSERT INTO dbo.JobExtensionRequest
                        (Job_ID, RequestedByParentId, Sitter_ID, AdditionalMinutes, PreviousEndAt, ProposedEndAt, Status, CreatedAtUtc, IsDeleted)
                      VALUES (@p0, @p1, @p2, @p3, @p4, @p5, 'Pending', SYSUTCDATETIME(), 0);
                      SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    jobId, currentUserId, sitterId, additionalMinutes, currentEnd, proposedEnd).Single();

                tx.Commit();

                try
                {
                    notifications?.CreateNotification(new NotificationDto
                    {
                        UserId = sitterId,
                        UserRole = UserRole.Sitter.ToDisplayString(),
                        Type = "JobExtensionRequested",
                        Message = $"Parent requested +{additionalMinutes} min extension for booking #{jobId} (until {proposedEnd:hh:mm tt})."
                    }, jobId);
                }
                catch { /* best-effort notification */ }

                return LoadExtensionRows(db, jobId).FirstOrDefault(x => x.ExtensionId == newId);
            }
        }

        public static JobExtensionRequestDto AcceptExtension(
            BabySitterBooking_and_BabyMinderEntities db,
            INotificationService notifications,
            int jobId,
            int extensionId,
            int currentUserId,
            string currentRole)
        {
            if (jobId <= 0 || extensionId <= 0)
                throw new ArgumentException("Job ID and Extension ID must be positive integers.");
            if (!string.Equals(currentRole, UserRole.Sitter.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Only the assigned babysitter can accept a time-extension request.");
            if (!HasExtensionTable(db))
                throw new InvalidOperationException("Booking time extensions are not enabled on the current database schema.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != currentUserId)
                throw new UnauthorizedAccessException("Access denied: only the assigned babysitter can respond to this request.");

            EnsureJobEligibleForExtension(job);

            using (var tx = db.Database.BeginTransaction())
            {
                try
                {
                    AcquireAppLock(db, $"SitterBooking:{currentUserId}");
                    AcquireAppLock(db, $"JobExt:{jobId}");

                    var freshJob = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
                    if (freshJob == null)
                        throw new KeyNotFoundException("Job not found.");
                    if (freshJob.AssignedSitter_ID != currentUserId)
                        throw new UnauthorizedAccessException("Access denied: only the assigned babysitter can respond to this request.");

                    EnsureJobEligibleForExtension(freshJob);

                    var req = LoadExtensionRows(db, jobId).FirstOrDefault(x => x.ExtensionId == extensionId);
                    if (req == null)
                        throw new KeyNotFoundException("Extension request not found.");
                    if (!string.Equals(req.Status, "Pending", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Extension request has already been {req.Status.ToLowerInvariant()}.");

                    DateTime currentEnd = ComputeEffectiveEndAt(db, freshJob);
                    DateTime proposedEnd = currentEnd.AddMinutes(req.AdditionalMinutes);
                    if (proposedEnd.Date != freshJob.JobDate.Date && proposedEnd > freshJob.JobDate.Date.AddDays(1).AddMinutes(-1))
                        throw new InvalidOperationException("Booking extensions cannot cross past 23:59 on the booking date.");

                    ValidateSitterAvailableForWindow(db, currentUserId, freshJob.Job_ID, freshJob.JobDate, currentEnd, proposedEnd);

                    int updated = db.Database.ExecuteSqlCommand(
                        @"UPDATE dbo.JobExtensionRequest
                          SET Status = 'Accepted',
                              PreviousEndAt = @p0,
                              ProposedEndAt = @p1,
                              RespondedAtUtc = SYSUTCDATETIME(),
                              RespondedByUserId = @p2
                          WHERE Extension_ID = @p3 AND Job_ID = @p4 AND Status = 'Pending' AND IsDeleted = 0",
                        currentEnd, proposedEnd, currentUserId, extensionId, jobId);

                    if (updated == 0)
                        throw new InvalidOperationException("Extension request is no longer pending.");

                    decimal hourlyRate = ResolveHourlyRateForJob(db, freshJob, currentUserId);
                    decimal additionalCharge = Math.Round(
                        hourlyRate * ((decimal)req.AdditionalMinutes / 60m),
                        2,
                        MidpointRounding.AwayFromZero);

                    if (additionalCharge > 0m)
                    {
                        decimal currentPayment = freshJob.Payment ?? 0m;
                        freshJob.Payment = Math.Round(currentPayment + additionalCharge, 2, MidpointRounding.AwayFromZero);
                        db.SaveChanges();
                    }

                    tx.Commit();

                    try
                    {
                        if (freshJob.Parent_ID.HasValue)
                        {
                            string payNote = additionalCharge > 0m
                                ? $", +{additionalCharge:0.##} PKR; updated total: {(freshJob.Payment ?? 0m):0.##} PKR"
                                : string.Empty;
                            notifications?.CreateNotification(new NotificationDto
                            {
                                UserId = freshJob.Parent_ID.Value,
                                UserRole = UserRole.Parent.ToDisplayString(),
                                Type = "JobExtensionAccepted",
                                Message = $"Babysitter accepted your +{req.AdditionalMinutes} min extension for booking #{jobId} (new end: {proposedEnd:hh:mm tt}{payNote})."
                            }, jobId);
                        }
                    }
                    catch { /* best-effort notification */ }

                    return LoadExtensionRows(db, jobId).FirstOrDefault(x => x.ExtensionId == extensionId);
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
        }

        /// <summary>
        /// Resolves the sitter's authoritative hourly rate for the booking date
        /// (SitterAvailability.HourlyRate for that date, then Babysitter.HourlyRate,
        /// then pro-rated Job.Payment / original slot hours if sitter rate is unset).
        /// </summary>
        private static decimal ResolveHourlyRateForJob(
            BabySitterBooking_and_BabyMinderEntities db,
            Job job,
            int sitterId)
        {
            var availRate = db.SitterAvailabilities
                .Where(a => a.Sitter_ID == sitterId
                         && !a.IsDeleted
                         && a.AvailableDate == job.JobDate
                         && a.HourlyRate != null
                         && a.HourlyRate > 0)
                .OrderByDescending(a => a.Availability_ID)
                .Select(a => a.HourlyRate)
                .FirstOrDefault();

            if (availRate.HasValue && availRate.Value > 0m)
                return availRate.Value;

            var sitterRate = db.Babysitters
                .Where(b => b.Sitter_ID == sitterId && !b.IsDeleted)
                .Select(b => b.HourlyRate)
                .FirstOrDefault();

            if (sitterRate.HasValue && sitterRate.Value > 0m)
                return sitterRate.Value;

            if (job.Payment.HasValue && job.Payment.Value > 0m)
            {
                var slots = db.JobTimeSlots
                    .Where(js => js.Job_ID == job.Job_ID && js.Slot_ID.HasValue)
                    .Join(db.TimeSlots, js => js.Slot_ID.Value, ts => ts.Slot_ID, (js, ts) => ts)
                    .ToList();
                double origHours = slots
                    .Where(ts => ts.StartTime.HasValue && ts.EndTime.HasValue)
                    .Sum(ts => (ts.EndTime.Value - ts.StartTime.Value).TotalHours);
                if (origHours > 0)
                    return Math.Round(job.Payment.Value / (decimal)origHours, 2, MidpointRounding.AwayFromZero);
            }

            return 0m;
        }

        public static JobExtensionRequestDto RejectExtension(
            BabySitterBooking_and_BabyMinderEntities db,
            INotificationService notifications,
            int jobId,
            int extensionId,
            string reason,
            int currentUserId,
            string currentRole)
        {
            if (jobId <= 0 || extensionId <= 0)
                throw new ArgumentException("Job ID and Extension ID must be positive integers.");
            if (!string.Equals(currentRole, UserRole.Sitter.ToDisplayString(), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Only the assigned babysitter can reject a time-extension request.");
            if (!HasExtensionTable(db))
                throw new InvalidOperationException("Booking time extensions are not enabled on the current database schema.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null)
                throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != currentUserId)
                throw new UnauthorizedAccessException("Access denied: only the assigned babysitter can respond to this request.");

            using (var tx = db.Database.BeginTransaction())
            {
                AcquireAppLock(db, $"JobExt:{jobId}");

                var req = LoadExtensionRows(db, jobId).FirstOrDefault(x => x.ExtensionId == extensionId);
                if (req == null)
                    throw new KeyNotFoundException("Extension request not found.");
                if (!string.Equals(req.Status, "Pending", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Extension request has already been {req.Status.ToLowerInvariant()}.");

                string cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
                if (cleanReason != null && cleanReason.Length > 300)
                    cleanReason = cleanReason.Substring(0, 300);

                db.Database.ExecuteSqlCommand(
                    @"UPDATE dbo.JobExtensionRequest
                      SET Status = 'Rejected',
                          RejectionReason = @p0,
                          RespondedAtUtc = SYSUTCDATETIME(),
                          RespondedByUserId = @p1
                      WHERE Extension_ID = @p2 AND Job_ID = @p3 AND Status = 'Pending' AND IsDeleted = 0",
                    new SqlParameter("@p0", SqlDbType.NVarChar, 300) { Value = (object)cleanReason ?? DBNull.Value },
                    new SqlParameter("@p1", SqlDbType.Int) { Value = currentUserId },
                    new SqlParameter("@p2", SqlDbType.Int) { Value = extensionId },
                    new SqlParameter("@p3", SqlDbType.Int) { Value = jobId });

                tx.Commit();

                try
                {
                    if (job.Parent_ID.HasValue)
                    {
                        notifications?.CreateNotification(new NotificationDto
                        {
                            UserId = job.Parent_ID.Value,
                            UserRole = UserRole.Parent.ToDisplayString(),
                            Type = "JobExtensionRejected",
                            Message = $"Babysitter declined your +{req.AdditionalMinutes} min extension request for booking #{jobId}."
                        }, jobId);
                    }
                }
                catch { /* best-effort notification */ }

                return LoadExtensionRows(db, jobId).FirstOrDefault(x => x.ExtensionId == extensionId);
            }
        }

        public static DateTime ComputeEffectiveEndAt(BabySitterBooking_and_BabyMinderEntities db, Job job)
        {
            var baseEnd = db.JobTimeSlots
                .Where(js => js.Job_ID == job.Job_ID && js.Slot_ID.HasValue && js.TimeSlot != null && js.TimeSlot.EndTime.HasValue)
                .Select(js => js.TimeSlot.EndTime.Value)
                .ToList();

            TimeSpan endSpan = baseEnd.Any() ? baseEnd.Max() : new TimeSpan(23, 59, 0);
            int acceptedMinutes = GetAcceptedExtensionMinutes(db, job.Job_ID);
            return job.JobDate.Date.Add(endSpan).AddMinutes(acceptedMinutes);
        }

        private static void EnsureJobEligibleForExtension(Job job)
        {
            if (!job.AssignedSitter_ID.HasValue)
                throw new InvalidOperationException("Cannot extend an unassigned booking.");

            string status = (job.Status ?? string.Empty).Trim();
            bool eligible =
                string.Equals(status, JobStatus.Assigned.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "Confirmed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, JobStatus.SitterArrived.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, JobStatus.InProgress.ToDisplayString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "InProgress", StringComparison.OrdinalIgnoreCase);

            if (!eligible)
                throw new InvalidOperationException($"Bookings with status '{job.Status}' cannot be extended.");
        }

        private static void ValidateSitterAvailableForWindow(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int currentJobId,
            DateTime jobDate,
            DateTime windowStart,
            DateTime windowEnd)
        {
            var lockedUntil = db.Database.SqlQuery<DateTime?>(
                "SELECT TOP 1 SitterLockedUntil FROM dbo.Babysitter WHERE Sitter_ID = @p0 AND IsDeleted = 0",
                sitterId).FirstOrDefault();
            if (lockedUntil.HasValue && lockedUntil.Value > DateTime.UtcNow)
                throw new InvalidOperationException("The babysitter is currently locked out and cannot accept extensions.");

            // Check other active/assigned jobs for this sitter on the same date (including their accepted extensions + 30 min buffer)
            DateTime dayStart = jobDate.Date;
            DateTime dayEnd = dayStart.AddDays(1);
            var otherJobs = db.Jobs
                .Where(j => !j.IsDeleted
                         && j.Job_ID != currentJobId
                         && j.AssignedSitter_ID == sitterId
                         && j.JobDate >= dayStart && j.JobDate < dayEnd
                         && (j.Status == "Assigned" || j.Status == "Confirmed" || j.Status == "Sitter Arrived" || j.Status == "In Progress" || j.Status == "InProgress"))
                .ToList();

            foreach (var other in otherJobs)
            {
                var otherSlots = db.JobTimeSlots
                    .Where(js => js.Job_ID == other.Job_ID && js.Slot_ID.HasValue && js.TimeSlot != null && js.TimeSlot.StartTime.HasValue && js.TimeSlot.EndTime.HasValue)
                    .Select(js => new { Start = js.TimeSlot.StartTime.Value, End = js.TimeSlot.EndTime.Value })
                    .ToList();
                if (!otherSlots.Any())
                    continue;

                DateTime otherStart = other.JobDate.Date.Add(otherSlots.Min(s => s.Start));
                DateTime otherEnd = ComputeEffectiveEndAt(db, other);

                // Conflict if proposed [windowStart, windowEnd] overlaps [otherStart - 30m, otherEnd]
                if (windowStart < otherEnd && windowEnd > otherStart.AddMinutes(-30))
                {
                    throw new InvalidOperationException(
                        $"Extension conflicts with another booking (#{other.Job_ID} starting at {otherStart:hh:mm tt}).");
                }
            }
        }

        private static void AcquireAppLock(BabySitterBooking_and_BabyMinderEntities db, string resource)
        {
            int rc = db.Database.SqlQuery<int>(
                "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @rc;",
                resource).Single();
            if (rc < 0)
                throw new InvalidOperationException("Could not acquire concurrency lock for this booking extension.");
        }
    }
}
