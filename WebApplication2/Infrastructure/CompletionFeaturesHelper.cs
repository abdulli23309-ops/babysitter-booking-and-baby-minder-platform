using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class SubstituteLinkDto
    {
        public int SubstituteLinkId { get; set; }
        public int OwnerSitterId { get; set; }
        public int SubstituteSitterId { get; set; }
        public string SubstituteName { get; set; }
        public string RelationshipLabel { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class SubstitutionRequestDto
    {
        public int RequestId { get; set; }
        public int JobId { get; set; }
        public int OriginalSitterId { get; set; }
        public int SubstituteSitterId { get; set; }
        public int ParentId { get; set; }
        public string Reason { get; set; }
        public string Status { get; set; }
        public string ParentDecisionNote { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? DecidedAtUtc { get; set; }
    }

    public class UrgentDayOffRequestDto
    {
        public int UrgentRequestId { get; set; }
        public int SitterId { get; set; }
        public int JobId { get; set; }
        public int ParentId { get; set; }
        public string OffDate { get; set; }
        public string Reason { get; set; }
        public string Status { get; set; }
        public string ParentDecisionNote { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// Controlled helper for trusted substitutes (SUB-001/002/003), urgent day-off
    /// requests (AVL-007), quick reassurance (MON-005), parent alert opt-out (ALT-002),
    /// active-job instructions (FYP-004), task video evidence metadata (TSK-003),
    /// public sitter referral share links (PAR-014), and cry-triggered video-call
    /// invitations (CRY-009). All SQL is parameterized; missing tables handled narrowly.
    /// </summary>
    public static class CompletionFeaturesHelper
    {
        private static readonly HashSet<string> AllowedCallStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Calling", "Ringing", "Connecting", "Declined", "TimedOut", "Ended"
        };

        // ── SUB-001 / SUB-002: Trusted substitutes & approval requests ──
        public static List<SubstituteLinkDto> GetSubstitutes(BabySitterBooking_and_BabyMinderEntities db, int ownerSitterId)
        {
            try
            {
                return db.Database.SqlQuery<SubstituteLinkDto>(
                    @"SELECT s.SubstituteLink_ID AS SubstituteLinkId, s.OwnerSitter_ID AS OwnerSitterId,
                             s.SubstituteSitter_ID AS SubstituteSitterId, b.FullName AS SubstituteName,
                             s.RelationshipLabel, s.CreatedAtUtc
                      FROM dbo.SitterSubstituteProfile s
                      JOIN dbo.Babysitter b ON b.Sitter_ID = s.SubstituteSitter_ID AND b.IsDeleted = 0
                      WHERE s.OwnerSitter_ID = @p0 AND s.IsDeleted = 0 AND s.IsActive = 1
                      ORDER BY s.CreatedAtUtc DESC",
                    new SqlParameter("@p0", ownerSitterId)).ToList();
            }
            catch (SqlException ex) when (ex.Number == 208) { return new List<SubstituteLinkDto>(); }
        }

        public static SubstituteLinkDto AddSubstitute(BabySitterBooking_and_BabyMinderEntities db, int ownerSitterId, int substituteSitterId, string relationshipLabel)
        {
            if (ownerSitterId == substituteSitterId)
                throw new ArgumentException("A babysitter cannot add themselves as a substitute.");
            var target = db.Babysitters.FirstOrDefault(b => b.Sitter_ID == substituteSitterId && !b.IsDeleted);
            if (target == null)
                throw new KeyNotFoundException("Substitute babysitter account not found.");

            var existing = db.Database.SqlQuery<SubstituteLinkDto>(
                @"SELECT s.SubstituteLink_ID AS SubstituteLinkId, s.OwnerSitter_ID AS OwnerSitterId,
                         s.SubstituteSitter_ID AS SubstituteSitterId, b.FullName AS SubstituteName,
                         s.RelationshipLabel, s.CreatedAtUtc
                  FROM dbo.SitterSubstituteProfile s
                  JOIN dbo.Babysitter b ON b.Sitter_ID = s.SubstituteSitter_ID
                  WHERE s.OwnerSitter_ID = @p0 AND s.SubstituteSitter_ID = @p1 AND s.IsDeleted = 0",
                new SqlParameter("@p0", ownerSitterId),
                new SqlParameter("@p1", substituteSitterId)).FirstOrDefault();
            if (existing != null) return existing;

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.SitterSubstituteProfile (OwnerSitter_ID, SubstituteSitter_ID, RelationshipLabel)
                  VALUES (@p0, @p1, @p2); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", ownerSitterId),
                new SqlParameter("@p1", substituteSitterId),
                new SqlParameter("@p2", (object)relationshipLabel?.Trim() ?? DBNull.Value)).First();

            return new SubstituteLinkDto
            {
                SubstituteLinkId = id,
                OwnerSitterId = ownerSitterId,
                SubstituteSitterId = substituteSitterId,
                SubstituteName = target.FullName,
                RelationshipLabel = relationshipLabel?.Trim(),
                CreatedAtUtc = DateTime.UtcNow
            };
        }

        public static SubstitutionRequestDto CreateSubstitutionRequest(
            BabySitterBooking_and_BabyMinderEntities db,
            int originalSitterId,
            int jobId,
            int substituteSitterId,
            string reason)
        {
            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != originalSitterId)
                throw new UnauthorizedAccessException("You can only request substitution for your own assigned booking.");

            int isLinked = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1) FROM dbo.SitterSubstituteProfile
                  WHERE OwnerSitter_ID = @p0 AND SubstituteSitter_ID = @p1 AND IsDeleted = 0 AND IsActive = 1",
                new SqlParameter("@p0", originalSitterId),
                new SqlParameter("@p1", substituteSitterId)).FirstOrDefault();
            if (isLinked == 0)
                throw new InvalidOperationException("Substitute must be on your trusted substitute list first.");

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.JobSubstitutionRequest
                    (Job_ID, OriginalSitter_ID, SubstituteSitter_ID, Parent_ID, Reason, Status)
                  VALUES (@p0, @p1, @p2, @p3, @p4, 'Pending'); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", jobId),
                new SqlParameter("@p1", originalSitterId),
                new SqlParameter("@p2", substituteSitterId),
                new SqlParameter("@p3", job.Parent_ID ?? 0),
                new SqlParameter("@p4", (object)reason?.Trim() ?? DBNull.Value)).First();

            return db.Database.SqlQuery<SubstitutionRequestDto>(
                @"SELECT Request_ID AS RequestId, Job_ID AS JobId, OriginalSitter_ID AS OriginalSitterId,
                         SubstituteSitter_ID AS SubstituteSitterId, Parent_ID AS ParentId,
                         Reason, Status, ParentDecisionNote, CreatedAtUtc, DecidedAtUtc
                  FROM dbo.JobSubstitutionRequest WHERE Request_ID = @p0",
                new SqlParameter("@p0", id)).First();
        }

        public static SubstitutionRequestDto DecideSubstitution(
            BabySitterBooking_and_BabyMinderEntities db,
            int parentId,
            int requestId,
            bool approve,
            string note)
        {
            var req = db.Database.SqlQuery<SubstitutionRequestDto>(
                @"SELECT Request_ID AS RequestId, Job_ID AS JobId, OriginalSitter_ID AS OriginalSitterId,
                         SubstituteSitter_ID AS SubstituteSitterId, Parent_ID AS ParentId,
                         Reason, Status, ParentDecisionNote, CreatedAtUtc, DecidedAtUtc
                  FROM dbo.JobSubstitutionRequest WHERE Request_ID = @p0",
                new SqlParameter("@p0", requestId)).FirstOrDefault();
            if (req == null) throw new KeyNotFoundException("Substitution request not found.");
            if (req.ParentId != parentId)
                throw new UnauthorizedAccessException("Only the booking parent can approve or reject this substitution.");
            if (req.Status != "Pending")
                throw new InvalidOperationException($"Request is already {req.Status}.");

            string newStatus = approve ? "Approved" : "Rejected";
            db.Database.ExecuteSqlCommand(
                @"UPDATE dbo.JobSubstitutionRequest
                  SET Status = @p0, ParentDecisionNote = @p1, DecidedAtUtc = SYSUTCDATETIME()
                  WHERE Request_ID = @p2",
                new SqlParameter("@p0", newStatus),
                new SqlParameter("@p1", (object)note?.Trim() ?? DBNull.Value),
                new SqlParameter("@p2", requestId));

            if (approve)
            {
                db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.Job SET AssignedSitter_ID = @p0 WHERE Job_ID = @p1",
                    new SqlParameter("@p0", req.SubstituteSitterId),
                    new SqlParameter("@p1", req.JobId));
            }

            req.Status = newStatus;
            req.ParentDecisionNote = note?.Trim();
            req.DecidedAtUtc = DateTime.UtcNow;
            return req;
        }

        // ── AVL-007: Urgent day-off request for already-booked dates ──
        public static UrgentDayOffRequestDto CreateUrgentDayOff(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int jobId,
            DateTime offDate,
            string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                throw new ArgumentException("A reason is required for an urgent day-off request.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Conflicting booking not found.");
            if (job.AssignedSitter_ID != sitterId)
                throw new UnauthorizedAccessException("You can only submit urgent day-off requests for your own bookings.");

            var existing = db.Database.SqlQuery<UrgentDayOffRequestDto>(
                @"SELECT UrgentRequest_ID AS UrgentRequestId, Sitter_ID AS SitterId, Job_ID AS JobId,
                         Parent_ID AS ParentId, CONVERT(varchar(10), OffDate, 23) AS OffDate,
                         Reason, Status, ParentDecisionNote, CreatedAtUtc
                  FROM dbo.UrgentDayOffRequest
                  WHERE Sitter_ID = @p0 AND Job_ID = @p1 AND OffDate = @p2 AND Status = 'Pending'",
                new SqlParameter("@p0", sitterId),
                new SqlParameter("@p1", jobId),
                new SqlParameter("@p2", SqlDbType.Date) { Value = offDate.Date }).FirstOrDefault();
            if (existing != null) return existing;

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.UrgentDayOffRequest (Sitter_ID, Job_ID, Parent_ID, OffDate, Reason, Status)
                  VALUES (@p0, @p1, @p2, @p3, @p4, 'Pending'); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", sitterId),
                new SqlParameter("@p1", jobId),
                new SqlParameter("@p2", job.Parent_ID ?? 0),
                new SqlParameter("@p3", SqlDbType.Date) { Value = offDate.Date },
                new SqlParameter("@p4", reason.Trim())).First();

            return db.Database.SqlQuery<UrgentDayOffRequestDto>(
                @"SELECT UrgentRequest_ID AS UrgentRequestId, Sitter_ID AS SitterId, Job_ID AS JobId,
                         Parent_ID AS ParentId, CONVERT(varchar(10), OffDate, 23) AS OffDate,
                         Reason, Status, ParentDecisionNote, CreatedAtUtc
                  FROM dbo.UrgentDayOffRequest WHERE UrgentRequest_ID = @p0",
                new SqlParameter("@p0", id)).First();
        }

        // ── MON-005: One-tap sitter reassurance message (idempotent + parent/co-parent notification) ──
        public static object SendQuickReassurance(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int jobId,
            int? childId,
            string messageText,
            string clientMessageKey)
        {
            if (string.IsNullOrWhiteSpace(messageText))
                messageText = "I am here, taking care of baby, you relax.";
            string cleanMsg = messageText.Trim();

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != sitterId)
                throw new UnauthorizedAccessException("Only the assigned babysitter can send reassurance for this job.");

            if (!string.IsNullOrWhiteSpace(clientMessageKey))
            {
                int dup = db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM dbo.JobQuickReassurance WHERE Job_ID = @p0 AND ClientMessageKey = @p1",
                    new SqlParameter("@p0", jobId),
                    new SqlParameter("@p1", clientMessageKey.Trim())).FirstOrDefault();
                if (dup > 0) return new { duplicate = true, jobId, messageText = cleanMsg };
            }

            // Server-side 10-second cooldown against rapid duplicate clicks with different client keys.
            int recentDup = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM dbo.JobQuickReassurance
                  WHERE Job_ID = @p0
                    AND Sitter_ID = @p1
                    AND MessageText = @p2
                    AND CreatedAtUtc >= DATEADD(SECOND, -10, SYSUTCDATETIME())",
                new SqlParameter("@p0", jobId),
                new SqlParameter("@p1", sitterId),
                new SqlParameter("@p2", cleanMsg)).FirstOrDefault();
            if (recentDup > 0)
                return new { duplicate = true, jobId, messageText = cleanMsg };

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.JobQuickReassurance (Job_ID, Sitter_ID, Child_ID, MessageText, ClientMessageKey)
                  VALUES (@p0, @p1, @p2, @p3, @p4); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", jobId),
                new SqlParameter("@p1", sitterId),
                new SqlParameter("@p2", (object)childId ?? DBNull.Value),
                new SqlParameter("@p3", cleanMsg),
                new SqlParameter("@p4", (object)clientMessageKey?.Trim() ?? DBNull.Value)).First();

            // Notify the booking's primary parent and approved co-parent(s) in the child's family
            // (emergency-only ChildGuardian links are excluded). Respect EmergencyOnlyMode if set.
            var recipientIds = new HashSet<int>();
            if (job.Parent_ID.HasValue && job.Parent_ID.Value > 0)
                recipientIds.Add(job.Parent_ID.Value);

            var familyRecipients = db.Database.SqlQuery<int>(
                @"SELECT DISTINCT pId FROM (
                      SELECT c.Parent_ID AS pId
                      FROM dbo.Child c
                      WHERE c.IsDeleted = 0
                        AND c.Parent_ID IS NOT NULL
                        AND (c.Child_ID = @p1 OR EXISTS (
                            SELECT 1 FROM dbo.JobChildren jc
                            WHERE jc.Job_ID = @p0 AND jc.Child_ID = c.Child_ID AND jc.IsDeleted = 0
                        ))
                      UNION
                      SELECT fm.Parent_ID AS pId
                      FROM dbo.Child c
                      INNER JOIN dbo.FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID AND fa.IsDeleted = 0
                      INNER JOIN dbo.FamilyMember fm ON fm.Family_ID = fa.Family_ID
                      WHERE c.IsDeleted = 0
                        AND fm.IsDeleted = 0
                        AND fm.Status = N'Approved'
                        AND fm.MemberRole IN (N'Primary', N'CoParent')
                        AND (c.Child_ID = @p1 OR EXISTS (
                            SELECT 1 FROM dbo.JobChildren jc
                            WHERE jc.Job_ID = @p0 AND jc.Child_ID = c.Child_ID AND jc.IsDeleted = 0
                        ))
                  ) r
                  WHERE r.pId > 0",
                new SqlParameter("@p0", jobId),
                new SqlParameter("@p1", (object)job.Child_ID ?? DBNull.Value)).ToList();

            foreach (var pid in familyRecipients)
                recipientIds.Add(pid);

            var sitter = db.Babysitters.FirstOrDefault(s => s.Sitter_ID == sitterId && !s.IsDeleted);
            string sitterName = sitter?.FullName ?? "Your babysitter";
            string notifMsg = $"{sitterName}: {cleanMsg}";

            foreach (var pid in recipientIds)
            {
                bool emergencyOnly = false;
                try
                {
                    emergencyOnly = db.Database.SqlQuery<int>(
                        "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.ParentAlertPreference WHERE Parent_ID = @p0 AND EmergencyOnlyMode = 1) THEN 1 ELSE 0 END",
                        new SqlParameter("@p0", pid)).FirstOrDefault() == 1;
                }
                catch { /* table optional */ }

                if (emergencyOnly) continue;

                db.Database.ExecuteSqlCommand(
                    @"INSERT INTO dbo.Notification (UserID, UserRole, Message, IsRead, CreatedAt, Type, IsDeleted, Job_ID)
                      VALUES (@p0, N'Parent', @p1, 0, GETDATE(), N'SitterReassurance', 0, @p2)",
                    new SqlParameter("@p0", pid),
                    new SqlParameter("@p1", notifMsg),
                    new SqlParameter("@p2", jobId));
            }

            return new { reassuranceId = id, duplicate = false, jobId, messageText = cleanMsg, notifiedCount = recipientIds.Count };
        }

        private sealed class QuickReassuranceRow
        {
            public int Reassurance_ID { get; set; }
            public int Job_ID { get; set; }
            public int Sitter_ID { get; set; }
            public int? Child_ID { get; set; }
            public string MessageText { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public string SitterName { get; set; }
        }

        public static List<object> GetQuickReassuranceForJob(
            BabySitterBooking_and_BabyMinderEntities db,
            int userId,
            string role,
            int jobId)
        {
            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");

            bool isParent = string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase);
            bool isSitter = string.Equals(role, "Sitter", StringComparison.OrdinalIgnoreCase);
            if (isParent && !GuardianAccessHelper.ParentCanAccessJob(db, userId, job))
                throw new UnauthorizedAccessException("You are not authorized to view reassurance messages for this booking.");
            if (isSitter && job.AssignedSitter_ID != userId)
                throw new UnauthorizedAccessException("You are not authorized to view reassurance messages for this booking.");
            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException("Unauthorized.");

            var rows = db.Database.SqlQuery<QuickReassuranceRow>(
                @"SELECT r.Reassurance_ID, r.Job_ID, r.Sitter_ID, r.Child_ID, r.MessageText, r.CreatedAtUtc,
                         b.FullName AS SitterName
                  FROM dbo.JobQuickReassurance r
                  LEFT JOIN dbo.Babysitter b ON b.Sitter_ID = r.Sitter_ID
                  WHERE r.Job_ID = @p0
                  ORDER BY r.CreatedAtUtc DESC, r.Reassurance_ID DESC",
                new SqlParameter("@p0", jobId)).ToList();

            return rows.Select(r => (object)new
            {
                reassuranceId = r.Reassurance_ID,
                jobId = r.Job_ID,
                sitterId = r.Sitter_ID,
                sitterName = r.SitterName ?? "Babysitter",
                childId = r.Child_ID,
                messageText = r.MessageText,
                createdAtUtc = r.CreatedAtUtc
            }).ToList();
        }

        // ── ALT-002: Explicit parent alert opt-out / emergency-only preferences ──
        public static object GetAlertPreference(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            var row = db.Database.SqlQuery<AlertPrefRow>(
                "SELECT ReceivePrimaryAlerts, EmergencyOnlyMode, UpdatedAtUtc FROM dbo.ParentAlertPreference WHERE Parent_ID = @p0",
                new SqlParameter("@p0", parentId)).FirstOrDefault();
            if (row == null)
                return new { parentId, receivePrimaryAlerts = true, emergencyOnlyMode = false };
            return new { parentId, receivePrimaryAlerts = row.ReceivePrimaryAlerts, emergencyOnlyMode = row.EmergencyOnlyMode, updatedAtUtc = row.UpdatedAtUtc };
        }

        public static object SaveAlertPreference(BabySitterBooking_and_BabyMinderEntities db, int parentId, bool receivePrimary, bool emergencyOnly)
        {
            db.Database.ExecuteSqlCommand(
                @"IF EXISTS (SELECT 1 FROM dbo.ParentAlertPreference WHERE Parent_ID = @p0)
                    UPDATE dbo.ParentAlertPreference SET ReceivePrimaryAlerts = @p1, EmergencyOnlyMode = @p2, UpdatedAtUtc = SYSUTCDATETIME() WHERE Parent_ID = @p0;
                  ELSE
                    INSERT INTO dbo.ParentAlertPreference (Parent_ID, ReceivePrimaryAlerts, EmergencyOnlyMode) VALUES (@p0, @p1, @p2);",
                new SqlParameter("@p0", parentId),
                new SqlParameter("@p1", receivePrimary),
                new SqlParameter("@p2", emergencyOnly));
            return GetAlertPreference(db, parentId);
        }

        // ── FYP-004: Parent-to-sitter active-job instructions ──
        public static object AddInstruction(BabySitterBooking_and_BabyMinderEntities db, int parentId, int jobId, int? childId, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("Instruction text is required.");
            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");
            if (job.Parent_ID != parentId)
                throw new UnauthorizedAccessException("Only the booking parent can add instructions.");

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.JobParentInstruction (Job_ID, Parent_ID, Child_ID, InstructionText)
                  VALUES (@p0, @p1, @p2, @p3); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", jobId),
                new SqlParameter("@p1", parentId),
                new SqlParameter("@p2", (object)childId ?? DBNull.Value),
                new SqlParameter("@p3", text.Trim())).First();
            return new { instructionId = id, jobId, childId, text = text.Trim() };
        }

        public static List<InstructionDto> GetInstructions(BabySitterBooking_and_BabyMinderEntities db, int userId, string role, int jobId)
        {
            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");

            bool isParent = string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase) && job.Parent_ID == userId;
            bool isSitter = string.Equals(role, "Sitter", StringComparison.OrdinalIgnoreCase) && job.AssignedSitter_ID == userId;
            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException("Not authorized to view instructions for this job.");

            try
            {
                return db.Database.SqlQuery<InstructionDto>(
                    @"SELECT Instruction_ID AS InstructionId, Job_ID AS JobId, Parent_ID AS ParentId,
                             Child_ID AS ChildId, InstructionText, CreatedAtUtc
                      FROM dbo.JobParentInstruction
                      WHERE Job_ID = @p0 AND IsDeleted = 0
                      ORDER BY CreatedAtUtc DESC",
                    new SqlParameter("@p0", jobId)).ToList();
            }
            catch (SqlException ex) when (ex.Number == 208) { return new List<InstructionDto>(); }
        }

        // ── ERN-003: Simulated cancellation compensation earnings line ──
        public static object GetCancellationCompensationEarnings(BabySitterBooking_and_BabyMinderEntities db, int sitterId)
        {
            try
            {
                var rows = db.Database.SqlQuery<CancellationLedgerEntryDto>(
                    @"SELECT Ledger_ID AS LedgerId, Job_ID AS JobId, CancelledByRole, PayeeRole,
                             BaseAmountPkr, CompensationRate, CompensationPkr, Timing,
                             IsEmergencyOrIllness, PolicyNote, Status, CreatedAtUtc
                      FROM dbo.CancellationCompensationLedger
                      WHERE PayeeRole = 'Sitter' AND PayeeUserId = @p0 AND IsDeleted = 0
                      ORDER BY CreatedAtUtc DESC",
                    new SqlParameter("@p0", sitterId)).ToList();

                decimal total = rows.Sum(r => r.CompensationPkr);
                return new { sitterId, isSimulated = true, totalCompensationPkr = total, entries = rows };
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return new { sitterId, isSimulated = true, totalCompensationPkr = 0m, entries = new List<CancellationLedgerEntryDto>() };
            }
        }

        // ── TSK-003: Task-specific video evidence metadata & authorized listing ──
        public static TaskEvidenceDto RecordTaskEvidence(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int jobId,
            string taskKey,
            int? childId,
            string relativeFilePath,
            string mimeType,
            long fileSizeBytes,
            string clientUploadKey)
        {
            if (string.IsNullOrWhiteSpace(taskKey)) throw new ArgumentException("taskKey is required.");
            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != sitterId)
                throw new UnauthorizedAccessException("Only the assigned babysitter can upload task evidence.");

            if (!string.IsNullOrWhiteSpace(clientUploadKey))
            {
                var dup = db.Database.SqlQuery<TaskEvidenceDto>(
                    @"SELECT Evidence_ID AS EvidenceId, Job_ID AS JobId, TaskKey, Sitter_ID AS SitterId,
                             Child_ID AS ChildId, RelativeFilePath, MimeType, FileSizeBytes, CreatedAtUtc
                      FROM dbo.JobTaskEvidence
                      WHERE Job_ID = @p0 AND ClientUploadKey = @p1 AND IsDeleted = 0",
                    new SqlParameter("@p0", jobId),
                    new SqlParameter("@p1", clientUploadKey.Trim())).FirstOrDefault();
                if (dup != null) return dup;
            }

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.JobTaskEvidence
                    (Job_ID, TaskKey, Sitter_ID, Child_ID, RelativeFilePath, MimeType, FileSizeBytes, ClientUploadKey)
                  VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", jobId),
                new SqlParameter("@p1", taskKey.Trim()),
                new SqlParameter("@p2", sitterId),
                new SqlParameter("@p3", (object)childId ?? DBNull.Value),
                new SqlParameter("@p4", relativeFilePath),
                new SqlParameter("@p5", mimeType),
                new SqlParameter("@p6", fileSizeBytes),
                new SqlParameter("@p7", (object)clientUploadKey?.Trim() ?? DBNull.Value)).First();

            return db.Database.SqlQuery<TaskEvidenceDto>(
                @"SELECT Evidence_ID AS EvidenceId, Job_ID AS JobId, TaskKey, Sitter_ID AS SitterId,
                         Child_ID AS ChildId, RelativeFilePath, MimeType, FileSizeBytes, CreatedAtUtc
                  FROM dbo.JobTaskEvidence WHERE Evidence_ID = @p0",
                new SqlParameter("@p0", id)).First();
        }

        public static List<TaskEvidenceDto> GetTaskEvidenceForJob(BabySitterBooking_and_BabyMinderEntities db, int userId, string role, int jobId)
        {
            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");

            bool isParent = string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase) && GuardianAccessHelper.ParentCanAccessJob(db, userId, job);
            bool isSitter = string.Equals(role, "Sitter", StringComparison.OrdinalIgnoreCase) && job.AssignedSitter_ID == userId;
            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException("Not authorized to view task evidence for this job.");

            try
            {
                return db.Database.SqlQuery<TaskEvidenceDto>(
                    @"SELECT Evidence_ID AS EvidenceId, Job_ID AS JobId, TaskKey, Sitter_ID AS SitterId,
                             Child_ID AS ChildId, RelativeFilePath, MimeType, FileSizeBytes, CreatedAtUtc
                      FROM dbo.JobTaskEvidence WHERE Job_ID = @p0 AND IsDeleted = 0 ORDER BY CreatedAtUtc DESC",
                    new SqlParameter("@p0", jobId)).ToList();
            }
            catch (SqlException ex) when (ex.Number == 208) { return new List<TaskEvidenceDto>(); }
        }

        public static TaskEvidenceDto GetTaskEvidenceById(BabySitterBooking_and_BabyMinderEntities db, int userId, string role, int evidenceId)
        {
            var ev = db.Database.SqlQuery<TaskEvidenceDto>(
                @"SELECT Evidence_ID AS EvidenceId, Job_ID AS JobId, TaskKey, Sitter_ID AS SitterId,
                         Child_ID AS ChildId, RelativeFilePath, MimeType, FileSizeBytes, CreatedAtUtc
                  FROM dbo.JobTaskEvidence WHERE Evidence_ID = @p0 AND IsDeleted = 0",
                new SqlParameter("@p0", evidenceId)).FirstOrDefault();
            if (ev == null) return null;

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == ev.JobId && !j.IsDeleted);
            bool isParent = job != null && string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase) && GuardianAccessHelper.ParentCanAccessJob(db, userId, job);
            bool isSitter = job != null && string.Equals(role, "Sitter", StringComparison.OrdinalIgnoreCase) && job.AssignedSitter_ID == userId;
            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException("Not authorized to download this task evidence.");
            return ev;
        }

        public sealed class InstructionDto
        {
            public int InstructionId { get; set; }
            public int JobId { get; set; }
            public int ParentId { get; set; }
            public int? ChildId { get; set; }
            public string InstructionText { get; set; }
            public DateTime CreatedAtUtc { get; set; }
        }

        public sealed class TaskEvidenceDto
        {
            public int EvidenceId { get; set; }
            public int JobId { get; set; }
            public string TaskKey { get; set; }
            public int SitterId { get; set; }
            public int? ChildId { get; set; }
            public string RelativeFilePath { get; set; }
            public string MimeType { get; set; }
            public long FileSizeBytes { get; set; }
            public DateTime CreatedAtUtc { get; set; }
        }

        // ── PAR-014: Public sitter share link (zero private family/booking exposure) ──
        public static object CreateShareLink(BabySitterBooking_and_BabyMinderEntities db, int parentId, int sitterId)
        {
            var sitter = db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (sitter == null) throw new KeyNotFoundException("Babysitter not found.");

            string token = Guid.NewGuid().ToString("N");
            db.Database.ExecuteSqlCommand(
                @"INSERT INTO dbo.ParentShareLink (ShareToken, Sitter_ID, CreatedByParent_ID)
                  VALUES (@p0, @p1, @p2);",
                new SqlParameter("@p0", token),
                new SqlParameter("@p1", sitterId),
                new SqlParameter("@p2", parentId));

            return new { shareToken = token, sitterName = sitter.FullName, path = $"/shared/sitter/{token}" };
        }

        public static object ResolveShareLink(BabySitterBooking_and_BabyMinderEntities db, string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            var sitterId = db.Database.SqlQuery<int?>(
                "SELECT TOP 1 Sitter_ID FROM dbo.ParentShareLink WHERE ShareToken = @p0 AND IsActive = 1 AND (ExpiresAtUtc IS NULL OR ExpiresAtUtc > SYSUTCDATETIME())",
                new SqlParameter("@p0", token.Trim())).FirstOrDefault();
            if (!sitterId.HasValue) return null;

            var s = db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId.Value && !b.IsDeleted);
            if (s == null) return null;
            var prefs = db.Database.SqlQuery<PublicSitterPrefsRow>(
                @"SELECT PreferredChildMinAgeYears, PreferredChildMaxAgeYears, PreferredChildGender
                  FROM dbo.Babysitter WHERE Sitter_ID = @p0 AND IsDeleted = 0",
                new SqlParameter("@p0", sitterId.Value)).FirstOrDefault();

            // Public safe fields ONLY (no email, phone, password, family, or booking data).
            return new
            {
                fullName = s.FullName,
                experienceYears = s.ExperienceYears,
                hourlyRate = s.HourlyRate,
                preferredChildMinAgeYears = prefs?.PreferredChildMinAgeYears,
                preferredChildMaxAgeYears = prefs?.PreferredChildMaxAgeYears,
                preferredChildGender = prefs?.PreferredChildGender,
                pictureAddress = s.PictureAddress
            };
        }

        internal sealed class PublicSitterPrefsRow
        {
            public int? PreferredChildMinAgeYears { get; set; }
            public int? PreferredChildMaxAgeYears { get; set; }
            public string PreferredChildGender { get; set; }
        }

        // ── CRY-009: Cry-triggered video call invitation state machine (deduped) ──
        public static object UpsertCallInvitation(
            BabySitterBooking_and_BabyMinderEntities db,
            string incidentKey,
            int? jobId,
            int? childId,
            int targetParentId,
            string miroTalkRoomId,
            string state)
        {
            if (string.IsNullOrWhiteSpace(incidentKey))
                throw new ArgumentException("incidentKey is required.");
            string normState = AllowedCallStates.Contains(state ?? "") ? state : "Calling";

            var existingId = db.Database.SqlQuery<int?>(
                "SELECT CallInvite_ID FROM dbo.CryCallInvitation WHERE IncidentKey = @p0 AND TargetParent_ID = @p1",
                new SqlParameter("@p0", incidentKey.Trim()),
                new SqlParameter("@p1", targetParentId)).FirstOrDefault();

            if (existingId.HasValue)
            {
                db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.CryCallInvitation SET State = @p0, UpdatedAtUtc = SYSUTCDATETIME() WHERE CallInvite_ID = @p1",
                    new SqlParameter("@p0", normState),
                    new SqlParameter("@p1", existingId.Value));
                return new { callInviteId = existingId.Value, incidentKey = incidentKey.Trim(), state = normState, deduplicated = true };
            }

            int id = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.CryCallInvitation (IncidentKey, Job_ID, Child_ID, TargetParent_ID, MiroTalkRoomId, State)
                  VALUES (@p0, @p1, @p2, @p3, @p4, @p5); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", incidentKey.Trim()),
                new SqlParameter("@p1", (object)jobId ?? DBNull.Value),
                new SqlParameter("@p2", (object)childId ?? DBNull.Value),
                new SqlParameter("@p3", targetParentId),
                new SqlParameter("@p4", (object)miroTalkRoomId ?? DBNull.Value),
                new SqlParameter("@p5", normState)).First();

            return new { callInviteId = id, incidentKey = incidentKey.Trim(), miroTalkRoomId, state = normState, deduplicated = false };
        }

        // ── TSK-003 (Nursery Device Recording): separate from dbo.FeedingRecording ──
        private sealed class TaskEvidenceReqRow
        {
            public int Request_ID { get; set; }
            public Guid PublicId { get; set; }
            public int Job_ID { get; set; }
            public int Child_ID { get; set; }
            public string TaskKey { get; set; }
            public string Status { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public DateTime? CompletedAtUtc { get; set; }
            public int? DurationSeconds { get; set; }
            public int? Evidence_ID { get; set; }
            public string FailureReason { get; set; }
        }

        public static bool HasTaskEvidenceRequestTable(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            try
            {
                return db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN OBJECT_ID(N'dbo.JobTaskEvidenceRequest', N'U') IS NOT NULL THEN 1 ELSE 0 END")
                    .FirstOrDefault() == 1;
            }
            catch { return false; }
        }

        public static object CreateTaskEvidenceRequest(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int jobId,
            int? requestedChildId,
            string taskKey)
        {
            if (!HasTaskEvidenceRequestTable(db))
                throw new InvalidOperationException("Task evidence recording queue is not provisioned on this database.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");
            if (job.AssignedSitter_ID != sitterId)
                throw new UnauthorizedAccessException("Only the assigned babysitter can request task evidence recording.");
            if (!MonitoringAccess.IsInProgressStatus(job.Status))
                throw new InvalidOperationException("Task evidence recording is only available while the sitting is In Progress.");

            int childId = requestedChildId.HasValue && requestedChildId.Value > 0
                ? requestedChildId.Value
                : (job.Child_ID ?? 0);
            if (childId <= 0)
                throw new ArgumentException("A valid childId is required for nursery recording.");

            int childInJob = db.Database.SqlQuery<int>(
                @"SELECT CASE WHEN EXISTS (
                      SELECT 1 FROM dbo.JobChildren WHERE Job_ID = @p0 AND Child_ID = @p1 AND IsDeleted = 0
                  ) OR EXISTS (
                      SELECT 1 FROM dbo.Job WHERE Job_ID = @p0 AND Child_ID = @p1 AND IsDeleted = 0
                  ) THEN 1 ELSE 0 END",
                jobId, childId).FirstOrDefault();
            if (childInJob == 0)
                throw new ArgumentException("The selected child does not belong to this booking.");

            string cleanTask = string.IsNullOrWhiteSpace(taskKey) ? "general" : taskKey.Trim().ToLowerInvariant();
            if (cleanTask.Length > 128) cleanTask = cleanTask.Substring(0, 128);

            // Auto-expire stale requests so the active index slot never wedges.
            db.Database.ExecuteSqlCommand(
                @"UPDATE dbo.JobTaskEvidenceRequest
                  SET Status = N'Failed',
                      FailureReason = N'Timed out waiting for nursery monitoring device.',
                      CompletedAtUtc = SYSUTCDATETIME()
                  WHERE Status = N'Requested' AND IsDeleted = 0
                    AND CreatedAtUtc < DATEADD(SECOND, -120, SYSUTCDATETIME());
                  UPDATE dbo.JobTaskEvidenceRequest
                  SET Status = N'Failed',
                      FailureReason = N'Timed out waiting for recording upload to complete.',
                      CompletedAtUtc = SYSUTCDATETIME()
                  WHERE Status IN (N'Recording', N'StopRequested', N'Uploading') AND IsDeleted = 0
                    AND CreatedAtUtc < DATEADD(SECOND, -300, SYSUTCDATETIME());");

            // Require an active paired nursery device and active MonitorSession (same safety gate as FeedingRecording).
            int activeDevices = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM dbo.MonitoringDeviceSession d
                  INNER JOIN dbo.IndependentMonitoringSession s ON s.IndependentMonitoringSession_ID = d.IndependentMonitoringSession_ID
                  WHERE s.Child_ID = @p0 AND s.Status = N'Active' AND s.IsDeleted = 0
                    AND d.RevokedAtUtc IS NULL AND d.ExpiresAtUtc > GETUTCDATE()",
                childId).Single();
            if (activeDevices == 0)
                throw new InvalidOperationException("No active paired nursery monitoring device is connected for this child.");

            int activeSessions = db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM dbo.MonitorSession
                  WHERE Job_ID = @p0 AND Child_ID = @p1 AND Status = N'Active' AND IsDeleted = 0",
                jobId, childId).Single();
            if (activeSessions == 0)
                throw new InvalidOperationException("Start live nursery monitoring for this child before requesting a task recording.");

            var publicId = Guid.NewGuid();
            try
            {
                db.Database.ExecuteSqlCommand(
                    @"INSERT INTO dbo.JobTaskEvidenceRequest
                          (PublicId, Job_ID, Child_ID, TaskKey, RequestedByUserId, RequestedByRole, Status)
                      VALUES (@p0, @p1, @p2, @p3, @p4, N'Sitter', N'Requested')",
                    new SqlParameter("@p0", publicId),
                    new SqlParameter("@p1", jobId),
                    new SqlParameter("@p2", childId),
                    new SqlParameter("@p3", cleanTask),
                    new SqlParameter("@p4", sitterId));
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                throw new InvalidOperationException("A task evidence recording is already requested for this child.");
            }

            return new
            {
                publicId,
                jobId,
                childId,
                taskKey = cleanTask,
                status = "Requested",
                maxDurationMs = 30000
            };
        }

        public static object StopTaskEvidenceRequest(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            Guid publicId)
        {
            if (!HasTaskEvidenceRequestTable(db))
                throw new KeyNotFoundException("Task evidence request not found.");

            var row = db.Database.SqlQuery<TaskEvidenceReqRow>(
                @"SELECT Request_ID, PublicId, Job_ID, Child_ID, TaskKey, Status, CreatedAtUtc, CompletedAtUtc, DurationSeconds, Evidence_ID, FailureReason
                  FROM dbo.JobTaskEvidenceRequest WHERE PublicId = @p0 AND IsDeleted = 0",
                publicId).FirstOrDefault();
            if (row == null) throw new KeyNotFoundException("Task evidence request not found.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == row.Job_ID && !j.IsDeleted);
            if (job == null || job.AssignedSitter_ID != sitterId)
                throw new UnauthorizedAccessException("Only the assigned babysitter can stop this recording.");

            db.Database.ExecuteSqlCommand(
                @"UPDATE dbo.JobTaskEvidenceRequest
                  SET Status = CASE WHEN Status = N'Requested' THEN N'Failed' ELSE N'StopRequested' END,
                      FailureReason = CASE WHEN Status = N'Requested' THEN N'Cancelled by babysitter before recording started.' ELSE FailureReason END,
                      CompletedAtUtc = CASE WHEN Status = N'Requested' THEN SYSUTCDATETIME() ELSE CompletedAtUtc END
                  WHERE Request_ID = @p0 AND Status IN (N'Requested', N'Recording')",
                row.Request_ID);

            return new { publicId, status = row.Status == "Requested" ? "Failed" : "StopRequested" };
        }

        public static List<object> GetTaskEvidenceRequestsForJob(
            BabySitterBooking_and_BabyMinderEntities db,
            int userId,
            string role,
            int jobId)
        {
            if (!HasTaskEvidenceRequestTable(db))
                return new List<object>();

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == jobId && !j.IsDeleted);
            if (job == null) throw new KeyNotFoundException("Job not found.");

            bool isParent = string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase);
            bool isSitter = string.Equals(role, "Sitter", StringComparison.OrdinalIgnoreCase);
            if (isParent && !GuardianAccessHelper.ParentCanAccessJob(db, userId, job))
                throw new UnauthorizedAccessException("Not authorized.");
            if (isSitter && job.AssignedSitter_ID != userId)
                throw new UnauthorizedAccessException("Not authorized.");
            if (!isParent && !isSitter)
                throw new UnauthorizedAccessException("Not authorized.");

            var rows = db.Database.SqlQuery<TaskEvidenceReqRow>(
                @"SELECT TOP 10 Request_ID, PublicId, Job_ID, Child_ID, TaskKey, Status, CreatedAtUtc, CompletedAtUtc, DurationSeconds, Evidence_ID, FailureReason
                  FROM dbo.JobTaskEvidenceRequest
                  WHERE Job_ID = @p0 AND IsDeleted = 0
                  ORDER BY CreatedAtUtc DESC, Request_ID DESC",
                jobId).ToList();

            return rows.Select(r => (object)new
            {
                publicId = r.PublicId,
                jobId = r.Job_ID,
                childId = r.Child_ID,
                taskKey = r.TaskKey,
                status = r.Status,
                createdAtUtc = r.CreatedAtUtc,
                completedAtUtc = r.CompletedAtUtc,
                durationSeconds = r.DurationSeconds,
                evidenceId = r.Evidence_ID,
                failureReason = r.FailureReason
            }).ToList();
        }

        public static object ClaimPendingTaskEvidenceForDevice(BabySitterBooking_and_BabyMinderEntities db, int childId)
        {
            if (!HasTaskEvidenceRequestTable(db) || childId <= 0)
                return null;

            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                var row = db.Database.SqlQuery<TaskEvidenceReqRow>(
                    @"SELECT TOP 1 r.Request_ID, r.PublicId, r.Job_ID, r.Child_ID, r.TaskKey, r.Status,
                             r.CreatedAtUtc, r.CompletedAtUtc, r.DurationSeconds, r.Evidence_ID, r.FailureReason
                      FROM dbo.JobTaskEvidenceRequest r WITH (UPDLOCK, READPAST)
                      INNER JOIN dbo.MonitorSession m ON m.Job_ID = r.Job_ID AND m.Child_ID = r.Child_ID AND m.Status = N'Active' AND m.IsDeleted = 0
                      WHERE r.Child_ID = @p0 AND r.Status = N'Requested' AND r.IsDeleted = 0
                      ORDER BY r.CreatedAtUtc ASC",
                    childId).FirstOrDefault();

                if (row == null)
                {
                    tx.Commit();
                    return null;
                }

                int updated = db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.JobTaskEvidenceRequest SET Status = N'Recording' WHERE Request_ID = @p0 AND Status = N'Requested'",
                    row.Request_ID);
                tx.Commit();

                if (updated == 0) return null;

                return new
                {
                    id = row.PublicId,
                    jobId = row.Job_ID,
                    childId = row.Child_ID,
                    taskKey = row.TaskKey,
                    maxDurationMs = 30000
                };
            }
        }

        public static string GetTaskEvidenceRequestStatusForDevice(BabySitterBooking_and_BabyMinderEntities db, int childId, Guid publicId)
        {
            if (!HasTaskEvidenceRequestTable(db)) return null;
            return db.Database.SqlQuery<string>(
                @"SELECT TOP 1 Status FROM dbo.JobTaskEvidenceRequest
                  WHERE PublicId = @p0 AND Child_ID = @p1 AND IsDeleted = 0",
                publicId, childId).FirstOrDefault();
        }

        public static object CompleteTaskEvidenceFromDevice(
            BabySitterBooking_and_BabyMinderEntities db,
            int childId,
            Guid publicId,
            string relPath,
            string mimeType,
            long fileSizeBytes,
            int? durationSeconds)
        {
            var row = db.Database.SqlQuery<TaskEvidenceReqRow>(
                @"SELECT TOP 1 Request_ID, PublicId, Job_ID, Child_ID, TaskKey, Status, CreatedAtUtc, CompletedAtUtc, DurationSeconds, Evidence_ID, FailureReason
                  FROM dbo.JobTaskEvidenceRequest
                  WHERE PublicId = @p0 AND Child_ID = @p1 AND IsDeleted = 0",
                publicId, childId).FirstOrDefault();
            if (row == null) throw new KeyNotFoundException("Task evidence request not found.");

            var job = db.Jobs.FirstOrDefault(j => j.Job_ID == row.Job_ID && !j.IsDeleted);
            int sitterId = job?.AssignedSitter_ID ?? 0;

            int evidenceId = db.Database.SqlQuery<int>(
                @"INSERT INTO dbo.JobTaskEvidence
                      (Job_ID, TaskKey, Sitter_ID, Child_ID, RelativeFilePath, MimeType, FileSizeBytes, ClientUploadKey)
                  VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7);
                  SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new SqlParameter("@p0", row.Job_ID),
                new SqlParameter("@p1", row.TaskKey),
                new SqlParameter("@p2", sitterId),
                new SqlParameter("@p3", row.Child_ID),
                new SqlParameter("@p4", relPath),
                new SqlParameter("@p5", mimeType),
                new SqlParameter("@p6", fileSizeBytes),
                new SqlParameter("@p7", $"dev-{publicId:N}")).First();

            db.Database.ExecuteSqlCommand(
                @"UPDATE dbo.JobTaskEvidenceRequest
                  SET Status = N'Completed', CompletedAtUtc = SYSUTCDATETIME(),
                      DurationSeconds = @p0, Evidence_ID = @p1
                  WHERE Request_ID = @p2",
                (object)durationSeconds ?? DBNull.Value,
                evidenceId,
                row.Request_ID);

            return new { ok = true, publicId, evidenceId, jobId = row.Job_ID, childId = row.Child_ID, taskKey = row.TaskKey };
        }

        public static void FailTaskEvidenceFromDevice(
            BabySitterBooking_and_BabyMinderEntities db,
            int childId,
            Guid publicId,
            string reason)
        {
            if (!HasTaskEvidenceRequestTable(db)) return;
            string safe = string.IsNullOrWhiteSpace(reason) ? "Device recording failed." : reason.Trim();
            if (safe.Length > 250) safe = safe.Substring(0, 250);
            db.Database.ExecuteSqlCommand(
                @"UPDATE dbo.JobTaskEvidenceRequest
                  SET Status = N'Failed', FailureReason = @p0, CompletedAtUtc = SYSUTCDATETIME()
                  WHERE PublicId = @p1 AND Child_ID = @p2 AND Status IN (N'Requested', N'Recording', N'StopRequested', N'Uploading')",
                safe, publicId, childId);
        }

        internal sealed class AlertPrefRow
        {
            public bool ReceivePrimaryAlerts { get; set; }
            public bool EmergencyOnlyMode { get; set; }
            public DateTime UpdatedAtUtc { get; set; }
        }
    }
}
