using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.DTOs;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class CryEscalationService : ICryEscalationService, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        public const int DefaultStageTimeoutSeconds = 30;

        /// <summary>
        /// Deterministic test hook: permits injecting a concurrent acknowledgement or barrier
        /// immediately after state advancement before notification emission.
        /// </summary>
        public static Action<int> OnAfterStageAdvanceHook { get; set; }

        /// <summary>
        /// Deterministic test hook: permits pausing the sweeper at the exact boundary
        /// after its final authorization check while holding UPDLOCK, HOLDLOCK, before notification emission.
        /// </summary>
        public static Action<int> OnAfterStatusCheckHook { get; set; }

        public CryEscalationService() : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true)
        {
        }

        public CryEscalationService(BabySitterBooking_and_BabyMinderEntities db, bool ownsContext = false)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
        }

        public CryEscalationStateDto TriggerTestCryEscalation(int childId, int callerUserId)
        {
            if (!IsTestCryAlertEnabled())
                throw new UnauthorizedAccessException("Test cry alerts are disabled in this environment.");
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));
            if (callerUserId <= 0)
                throw new ArgumentException("Caller User ID must be positive.", nameof(callerUserId));

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            EnsurePrimaryParentForTestAlert(child, callerUserId);
            return TriggerCryEscalationInternal(childId, null, Guid.NewGuid(), callerUserId, isTest: true);
        }

        public CryEscalationStateDto AdvanceTestEscalation(Guid alertId, int callerUserId)
        {
            if (!IsTestCryAlertEnabled())
                throw new UnauthorizedAccessException("Test cry alerts are disabled in this environment.");
            if (alertId == Guid.Empty)
                throw new ArgumentException("Alert ID is required.", nameof(alertId));
            if (callerUserId <= 0)
                throw new ArgumentException("Caller User ID must be positive.", nameof(callerUserId));

            var row = _db.Database.SqlQuery<EscalationStateRow>(
                "SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                "FROM CryEscalationState WHERE Alert_ID = @p0 AND IsDeleted = 0",
                alertId).FirstOrDefault();

            if (row == null)
                throw new KeyNotFoundException("Escalation record not found.");

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == row.Child_ID && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            EnsurePrimaryParentForTestAlert(child, callerUserId);

            if (string.Equals(row.Status, "Escalating", StringComparison.OrdinalIgnoreCase))
            {
                _db.Database.ExecuteSqlCommand(
                    "UPDATE CryEscalationState SET StageDueAtUtc = DATEADD(second, -2, GETUTCDATE()) WHERE Escalation_ID = @p0 AND Status = 'Escalating'",
                    row.Escalation_ID);
                ProcessDueFamilyEscalations();
            }

            return GetEscalationStatus(alertId, callerUserId);
        }

        private static bool IsTestCryAlertEnabled()
        {
            string flag = ConfigurationManager.AppSettings["EnableTestCryAlert"];
            return string.Equals(flag?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        private void EnsurePrimaryParentForTestAlert(Child child, int callerUserId)
        {
            var secondaryMembership = _db.Database.SqlQuery<int?>(
                "SELECT fm.Family_ID FROM FamilyMember fm " +
                "INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0 " +
                "WHERE fm.Parent_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0 AND fa.PrimaryParent_ID != @p0",
                callerUserId).FirstOrDefault();

            if (secondaryMembership.HasValue)
                throw new UnauthorizedAccessException("Only the Primary Parent can trigger test cry alerts.");

            bool isPrimaryOwner = (child.Parent_ID.HasValue && child.Parent_ID.Value == callerUserId) ||
                _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsPrimary = 1 AND IsDeleted = 0",
                    child.Child_ID, callerUserId).Single() > 0;

            if (!isPrimaryOwner)
                throw new UnauthorizedAccessException("Only the Primary Parent of this child can trigger test cry alerts.");
        }

        public CryEscalationStateDto TriggerCryEscalation(int childId, int? jobId, Guid alertId, int callerUserId)
        {
            return TriggerCryEscalationInternal(childId, jobId, alertId, callerUserId, isTest: false);
        }

        private CryEscalationStateDto TriggerCryEscalationInternal(int childId, int? jobId, Guid alertId, int callerUserId, bool isTest)
        {
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));
            if (callerUserId <= 0)
                throw new ArgumentException("Caller User ID must be positive.", nameof(callerUserId));
            if (alertId == Guid.Empty)
                alertId = Guid.NewGuid();

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            // Resolve existing family account associated with the child's owner (if any) without substituting Parent_ID for Family_ID.
            int familyId = 0;
            if (child.Parent_ID.HasValue)
            {
                familyId = _db.Database.SqlQuery<int>(
                    "SELECT TOP 1 Family_ID FROM FamilyAccount WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                    child.Parent_ID.Value).FirstOrDefault();

                if (familyId <= 0)
                {
                    familyId = _db.Database.SqlQuery<int>(
                        "SELECT TOP 1 Family_ID FROM FamilyMember WHERE Parent_ID = @p0 AND Status = 'Approved' AND IsDeleted = 0",
                        child.Parent_ID.Value).FirstOrDefault();
                }
            }

            // Authorize before any side effects (e.g., GetOrCreateFamily or DB inserts).
            ValidateCallerEscalationAccess(familyId, childId, callerUserId);

            int motherParentId = child.Parent_ID.HasValue ? child.Parent_ID.Value : callerUserId;

            if (familyId <= 0)
            {
                using (var familyService = new FamilyService(_db, ownsContext: false))
                {
                    var fam = familyService.GetOrCreateFamily(motherParentId);
                    familyId = fam.FamilyId;
                }
            }

            // Deduplication: if active escalation for this Alert_ID or Child already exists, return it
            using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                if (familyId > 0)
                {
                    _db.Database.ExecuteSqlCommand(
                        "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 5000; " +
                        "IF @rc < 0 THROW 50001, 'Could not acquire family escalation lock.', 1;",
                        $"FamilyEscalationLock:{familyId}");
                }

                const int StaleFallbackMinutes = 10;
                var nowUtc = DateTime.UtcNow;

                var existing = _db.Database.SqlQuery<EscalationStateRow>(
                    "SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                    "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                    "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                    "FROM CryEscalationState WITH (UPDLOCK) " +
                    "WHERE (Alert_ID = @p0 OR (Child_ID = @p1 AND Status IN ('Escalating', 'UnacknowledgedFallback'))) AND IsDeleted = 0 " +
                    "ORDER BY Escalation_ID DESC",
                    alertId, childId).FirstOrDefault();

                if (existing != null)
                {
                    bool isSameAlert = existing.Alert_ID == alertId;
                    bool isActivelyEscalating = string.Equals(existing.Status, "Escalating", StringComparison.OrdinalIgnoreCase);
                    bool isFreshFallback =
                        string.Equals(existing.Status, "UnacknowledgedFallback", StringComparison.OrdinalIgnoreCase) &&
                        existing.UpdatedAtUtc >= nowUtc.AddMinutes(-StaleFallbackMinutes);

                    if (isSameAlert || isActivelyEscalating || isFreshFallback)
                    {
                        tx.Commit();
                        return MapEscalationState(existing, callerUserId);
                    }

                    // Stale UnacknowledgedFallback row: supersede safely while preserving all history rows.
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE CryEscalationState SET Status = 'Superseded', IsFallbackActive = 0, UpdatedAtUtc = @p0 " +
                        "WHERE Escalation_ID = @p1 AND Status = 'UnacknowledgedFallback'",
                        nowUtc, existing.Escalation_ID);

                    ReleaseFallbackClaimsForEscalation(existing.Escalation_ID, nowUtc);

                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO CryEscalationHistory (Escalation_ID, Alert_ID, Stage, TargetUserId, NotificationSentAtUtc, ActionTaken, ActionAtUtc, IsDeleted) " +
                        "VALUES (@p0, @p1, @p2, @p3, @p4, 'Superseded', @p4, 0)",
                        existing.Escalation_ID, existing.Alert_ID, existing.CurrentStage, existing.CurrentContactUserId ?? motherParentId, nowUtc);
                }

                var sequence = BuildEscalationSequence(familyId, childId, child.Parent_ID);
                List<SequenceContact> stage1Parents;
                using (var familyService = new FamilyService(_db, ownsContext: false))
                {
                    stage1Parents = familyService.ResolveParentContactsForChild(familyId, childId, child.Parent_ID)
                        .GroupBy(p => p.ParentId)
                        .Select(g => new SequenceContact { ParentId = g.Key, TimeoutSeconds = g.First().TimeoutSeconds })
                        .ToList();
                }

                if (stage1Parents.Count == 0)
                {
                    stage1Parents.Add(new SequenceContact
                    {
                        ParentId = sequence.FirstOrDefault()?.ParentId ?? motherParentId,
                        TimeoutSeconds = sequence.FirstOrDefault()?.TimeoutSeconds ?? ResolveFamilyTimeoutSeconds(familyId)
                    });
                }

                int firstUserId = stage1Parents[0].ParentId;
                int stage1TimeoutSeconds = stage1Parents[0].TimeoutSeconds > 0
                    ? stage1Parents[0].TimeoutSeconds
                    : ResolveFamilyTimeoutSeconds(familyId);
                var dueUtc = nowUtc.AddSeconds(stage1TimeoutSeconds);

                int escalationId = _db.Database.SqlQuery<int>(
                    "INSERT INTO CryEscalationState " +
                    "(Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                    " StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, " +
                    " IsFallbackActive, FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc, IsDeleted) " +
                    "VALUES (@p0, @p1, @p2, @p3, 1, @p4, @p5, @p6, NULL, NULL, 0, NULL, 'Escalating', @p5, @p5, 0); " +
                    "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    alertId, childId, (object)jobId ?? DBNull.Value, familyId, firstUserId, nowUtc, dueUtc).Single();

                // Simultaneous Stage 1 notification for Primary Parent AND approved Co-Parent(s).
                string childName = !string.IsNullOrWhiteSpace(child.ChildName) ? child.ChildName : "Your baby";
                string stage1Msg = isTest
                    ? $"🧪 [TEST] Cry Video-Call Prompt (Stage 1): {childName} is crying! Tap to join live nursery monitoring."
                    : $"🚨 Cry Video-Call Prompt (Stage 1): {childName} is crying! Tap to join live nursery monitoring.";

                foreach (var parentContact in stage1Parents)
                {
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO CryEscalationHistory (Escalation_ID, Alert_ID, Stage, TargetUserId, NotificationSentAtUtc, ActionTaken, ActionAtUtc, IsDeleted) " +
                        "VALUES (@p0, @p1, 1, @p2, @p3, 'Notified', NULL, 0)",
                        escalationId, alertId, parentContact.ParentId, nowUtc);

                    InsertNotification(parentContact.ParentId, "Parent", stage1Msg, "CryAlertStage1", alertId);
                }

                tx.Commit();

                var createdRow = new EscalationStateRow
                {
                    Escalation_ID = escalationId,
                    Alert_ID = alertId,
                    Child_ID = childId,
                    Job_ID = jobId,
                    Family_ID = familyId,
                    CurrentStage = 1,
                    CurrentContactUserId = firstUserId,
                    StageStartedAtUtc = nowUtc,
                    StageDueAtUtc = dueUtc,
                    Status = "Escalating",
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };

                return MapEscalationState(createdRow, callerUserId);
            }
        }

        public CryEscalationStateDto AcknowledgeEscalation(Guid alertId, int callerUserId)
        {
            if (alertId == Guid.Empty)
                throw new ArgumentException("Alert ID must be provided.", nameof(alertId));
            if (callerUserId <= 0)
                throw new ArgumentException("Caller User ID must be positive.", nameof(callerUserId));

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                var row = _db.Database.SqlQuery<EscalationStateRow>(
                    "SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                    "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                    "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                    "FROM CryEscalationState WITH (UPDLOCK, HOLDLOCK) WHERE Alert_ID = @p0 AND IsDeleted = 0",
                    alertId).FirstOrDefault();

                if (row == null)
                    throw new KeyNotFoundException("No escalation record found for that alert ID.");

                // Authorize: caller must be a family member or child guardian
                ValidateCallerEscalationAccess(row.Family_ID, row.Child_ID, callerUserId);

                // Allow Primary Parent, approved Co-Parent, OR the currently notified active emergency guardian
                // (without conflating babysitter pause-approval permission CanApprovePause with cry acknowledgement).
                if (!HasAcknowledgePermission(row.Family_ID, row.Child_ID, callerUserId, row.Status, row.CurrentContactUserId))
                    throw new UnauthorizedAccessException("You do not have permission to acknowledge this alert.");

                if (string.Equals(row.Status, "Acknowledged", StringComparison.OrdinalIgnoreCase))
                {
                    tx.Commit();
                    return MapEscalationState(row, callerUserId);
                }

                var nowUtc = DateTime.UtcNow;

                // ATOMIC ACKNOWLEDGEMENT: serialized with sweeper via UPDLOCK, HOLDLOCK.
                // Acknowledgement also ends fallback playback: the escalation no longer qualifies
                // for fallback (IsFallbackActive = 0) and any active playback claim is released
                // in the same transaction.
                int affected = _db.Database.ExecuteSqlCommand(
                    "UPDATE CryEscalationState SET " +
                    "  Status = 'Acknowledged', IsFallbackActive = 0, AcknowledgedByUserId = @p0, AcknowledgedAtUtc = @p1, UpdatedAtUtc = @p1 " +
                    "WHERE Escalation_ID = @p2 AND Status IN ('Escalating', 'UnacknowledgedFallback', 'FallbackClaimed')",
                    callerUserId, nowUtc, row.Escalation_ID);

                if (affected > 0)
                {
                    // Invalidate any active playback claim so a connected monitoring device
                    // cannot continue (or start) fallback playback after acknowledgement.
                    ReleaseFallbackClaimsForEscalation(row.Escalation_ID, nowUtc);

                    // Record history
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO CryEscalationHistory (Escalation_ID, Alert_ID, Stage, TargetUserId, NotificationSentAtUtc, ActionTaken, ActionAtUtc, IsDeleted) " +
                        "VALUES (@p0, @p1, @p2, @p3, @p4, 'Acknowledged', @p4, 0)",
                        row.Escalation_ID, alertId, row.CurrentStage, callerUserId, nowUtc);

                    var caller = _db.Parents.FirstOrDefault(p => p.Parent_ID == callerUserId);
                    string callerName = caller?.FullName ?? "A family member";
                    var child = _db.Children.FirstOrDefault(c => c.Child_ID == row.Child_ID);
                    string childName = child?.ChildName ?? "Child";

                    // Notify primary parent if someone else acknowledged
                    var primaryParentId = _db.Database.SqlQuery<int>(
                        "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0",
                        row.Family_ID).FirstOrDefault();

                    if (primaryParentId > 0 && primaryParentId != callerUserId)
                    {
                        InsertNotification(primaryParentId, "Parent",
                            $"Cry Alert resolved: {callerName} acknowledged the alert for {childName}.",
                            "CryAlertAcknowledged", alertId);
                    }
                }

                tx.Commit();

                // Reload updated state
                var updated = _db.Database.SqlQuery<EscalationStateRow>(
                    "SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                    "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                    "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                    "FROM CryEscalationState WHERE Escalation_ID = @p0",
                    row.Escalation_ID).Single();

                return MapEscalationState(updated, callerUserId);
            }
        }

        /// <summary>
        /// Releases (soft-deletes) every active fallback playback claim for an escalation.
        /// Called by Acknowledgement within the same transaction so acknowledgement and
        /// active-claim invalidation are atomic. Safe to call repeatedly.
        /// </summary>
        private void ReleaseFallbackClaimsForEscalation(int escalationId, DateTime nowUtc)
        {
            _db.Database.ExecuteSqlCommand(
                @"UPDATE dbo.CryFallbackPlaybackClaim
                  SET Status = 'Released', PlaybackEndedAtUtc = @p0, IsDeleted = 1
                  WHERE Escalation_ID = @p1 AND IsDeleted = 0 AND Status IN ('Claimed', 'Playing')",
                nowUtc, escalationId);
        }

        /// <summary>
        /// Atomically acquires the fallback playback claim for an escalation on behalf of a monitoring
        /// device session. Locks the escalation (UPDLOCK, HOLDLOCK), verifies UnacknowledgedFallback +
        /// IsFallbackActive = 1, transitions expired claims, rejects if another active claim exists,
        /// validates the device session, then inserts the new claim. The unique filtered index on
        /// CryFallbackPlaybackClaim (IsDeleted = 0 AND Status IN ('Claimed','Playing')) is the
        /// database-enforced guarantee that an escalation cannot have more than one active claim.
        /// </summary>
        public FallbackClaimResult TryClaimFallbackPlayback(int escalationId, int deviceSessionId, int leaseSeconds = 60)
        {
            var result = new FallbackClaimResult();
            if (escalationId <= 0) { result.RejectReason = "Invalid escalation ID."; return result; }
            if (deviceSessionId <= 0) { result.RejectReason = "Invalid device session ID."; return result; }
            if (leaseSeconds <= 0) leaseSeconds = 60;

            var nowUtc = DateTime.UtcNow;
            var leaseExpiresAtUtc = nowUtc.AddSeconds(leaseSeconds);

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                var escalation = _db.Database.SqlQuery<EscalationStateRow>(
                    @"SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId,
                             StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive,
                             FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc
                      FROM CryEscalationState WITH (UPDLOCK, HOLDLOCK)
                      WHERE Escalation_ID = @p0 AND IsDeleted = 0", escalationId).FirstOrDefault();
                if (escalation == null) { tx.Rollback(); result.RejectReason = "Escalation not found."; return result; }
                if (!string.Equals(escalation.Status, "UnacknowledgedFallback", StringComparison.OrdinalIgnoreCase) || !escalation.IsFallbackActive)
                { tx.Rollback(); result.RejectReason = "Escalation is not in an active fallback state."; return result; }

                _db.Database.ExecuteSqlCommand(
                    @"UPDATE dbo.CryFallbackPlaybackClaim
                      SET Status = 'Expired', PlaybackEndedAtUtc = @p1, IsDeleted = 1
                      WHERE Escalation_ID = @p0 AND IsDeleted = 0 AND Status IN ('Claimed', 'Playing') AND LeaseExpiresAtUtc <= @p1",
                    escalationId, nowUtc);

                int activeCount = _db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1) FROM dbo.CryFallbackPlaybackClaim
                      WHERE Escalation_ID = @p0 AND IsDeleted = 0 AND Status IN ('Claimed', 'Playing') AND LeaseExpiresAtUtc > @p1",
                    escalationId, nowUtc).FirstOrDefault();
                if (activeCount > 0) { tx.Rollback(); result.RejectReason = "Fallback playback is already claimed by another monitoring session."; return result; }

                int deviceValid = _db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1)
                      FROM dbo.MonitoringDeviceSession d
                      JOIN dbo.IndependentMonitoringSession s ON s.IndependentMonitoringSession_ID = d.IndependentMonitoringSession_ID
                      WHERE d.MonitoringDeviceSession_ID = @p0 AND d.RevokedAtUtc IS NULL AND d.ExpiresAtUtc > @p1 AND s.Status = 'Active' AND s.IsDeleted = 0",
                    deviceSessionId, nowUtc).FirstOrDefault();
                if (deviceValid == 0) { tx.Rollback(); result.RejectReason = "Monitoring device session is not valid."; return result; }

                try
                {
                    int claimId = _db.Database.SqlQuery<int>(
                        @"INSERT INTO dbo.CryFallbackPlaybackClaim
                             (Escalation_ID, DeviceSession_ID, ClaimedAtUtc, LeaseExpiresAtUtc, Status, PlaybackStartedAtUtc, PlaybackEndedAtUtc, IsDeleted)
                          VALUES (@p0, @p1, @p2, @p3, 'Claimed', NULL, NULL, 0);
                          SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        escalationId, deviceSessionId, nowUtc, leaseExpiresAtUtc).Single();
                    tx.Commit();
                    result.Success = true;
                    result.ClaimId = claimId;
                    result.LeaseExpiresAtUtc = leaseExpiresAtUtc;
                    return result;
                }
                catch (System.Data.SqlClient.SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
                {
                    tx.Rollback();
                    result.RejectReason = "Fallback playback is already claimed by another monitoring session.";
                    return result;
                }
            }
        }

        /// <summary>
        /// Validates that an active, unexpired fallback playback claim exists for the given alert, that it
        /// belongs to the requesting device session, that the escalation is still UnacknowledgedFallback with
        /// IsFallbackActive = 1, and that the device session is still valid.
        /// </summary>
        public bool ValidateFallbackPlaybackClaim(Guid alertId, int childId, int deviceSessionId, out int escalationId)
        {
            escalationId = 0;
            if (alertId == Guid.Empty || childId <= 0 || deviceSessionId <= 0) return false;
            var nowUtc = DateTime.UtcNow;
            var escalation = _db.Database.SqlQuery<EscalationStateRow>(
                @"SELECT TOP 1 Escalation_ID, Status, IsFallbackActive
                  FROM CryEscalationState
                  WHERE Alert_ID = @p0 AND Child_ID = @p1 AND IsDeleted = 0", alertId, childId).FirstOrDefault();
            if (escalation == null) return false;
            if (!string.Equals(escalation.Status, "UnacknowledgedFallback", StringComparison.OrdinalIgnoreCase) || !escalation.IsFallbackActive)
                return false;
            int deviceValid = _db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM dbo.MonitoringDeviceSession d
                  JOIN dbo.IndependentMonitoringSession s ON s.IndependentMonitoringSession_ID = d.IndependentMonitoringSession_ID
                  WHERE d.MonitoringDeviceSession_ID = @p0 AND d.RevokedAtUtc IS NULL AND d.ExpiresAtUtc > @p1 AND s.Status = 'Active' AND s.IsDeleted = 0",
                deviceSessionId, nowUtc).FirstOrDefault();
            if (deviceValid == 0) return false;
            int claimActive = _db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM dbo.CryFallbackPlaybackClaim
                  WHERE Escalation_ID = @p0 AND DeviceSession_ID = @p1 AND IsDeleted = 0
                    AND Status IN ('Claimed', 'Playing') AND LeaseExpiresAtUtc > @p2",
                escalation.Escalation_ID, deviceSessionId, nowUtc).FirstOrDefault();
            if (claimActive == 0) return false;
            escalationId = escalation.Escalation_ID;
            return true;
        }

        public FamilySweepResultDto ProcessDueFamilyEscalations()
        {
            var nowUtc = DateTime.UtcNow;

            int lockResult = _db.Database.SqlQuery<int>(
                "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = 'FamilyEscalationSweeper', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @rc;")
                .FirstOrDefault();

            if (lockResult < 0)
            {
                return new FamilySweepResultDto
                {
                    ProcessedCount = 0,
                    AdvancedCount = 0,
                    ServerTimeUtc = nowUtc,
                    Success = true,
                    Message = "Sweeper already active in another execution."
                };
            }

            try
            {
                var dueIds = _db.Database.SqlQuery<int>(
                    "SELECT Escalation_ID FROM CryEscalationState " +
                    "WHERE Status = 'Escalating' AND StageDueAtUtc <= @p0 AND IsDeleted = 0",
                    nowUtc).ToList();

                int advancedCount = 0;

                foreach (var escalationId in dueIds)
                {
                    using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
                    {
                        var item = _db.Database.SqlQuery<EscalationStateRow>(
                            "SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                            "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                            "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                            "FROM CryEscalationState WITH (UPDLOCK, HOLDLOCK) " +
                            "WHERE Escalation_ID = @p0 AND IsDeleted = 0",
                            escalationId).FirstOrDefault();

                        if (item == null || !string.Equals(item.Status, "Escalating", StringComparison.OrdinalIgnoreCase) || item.StageDueAtUtc > nowUtc)
                        {
                            tx.Rollback();
                            continue;
                        }

                        // Deterministic test hook: permits pausing sweeper while holding UPDLOCK, HOLDLOCK
                        OnAfterStatusCheckHook?.Invoke(item.Escalation_ID);

                        var child = _db.Children.FirstOrDefault(c => c.Child_ID == item.Child_ID);
                        string childName = child?.ChildName ?? "Baby";

                        var sequence = BuildEscalationSequence(item.Family_ID, item.Child_ID, child?.Parent_ID);
                        int parentCount;
                        using (var familyService = new FamilyService(_db, ownsContext: false))
                        {
                            parentCount = familyService.ResolveParentContactsForChild(item.Family_ID, item.Child_ID, child?.Parent_ID)
                                .Select(p => p.ParentId)
                                .Distinct()
                                .Count();
                        }
                        if (parentCount <= 0) parentCount = 1;

                        // All parents (Primary + Co-Parent) are notified simultaneously at Stage 1.
                        // After Stage 1 timeout, escalate one-by-one through emergency guardians only.
                        int nextIndex = item.CurrentStage == 1
                            ? parentCount
                            : parentCount + (item.CurrentStage - 1);
                        var nextContact = (nextIndex >= 0 && nextIndex < sequence.Count) ? sequence[nextIndex] : null;

                        if (nextContact != null)
                        {
                            int targetStage = item.CurrentStage + 1;
                            int timeout = (nextContact.TimeoutSeconds >= 15 && nextContact.TimeoutSeconds <= 180)
                                ? nextContact.TimeoutSeconds
                                : DefaultStageTimeoutSeconds;
                            var due = nowUtc.AddSeconds(timeout);

                            // ATOMIC STATE ADVANCEMENT inside transaction
                            int affected = _db.Database.ExecuteSqlCommand(
                                "UPDATE CryEscalationState SET CurrentStage = @p0, CurrentContactUserId = @p1, " +
                                "  StageStartedAtUtc = @p2, StageDueAtUtc = @p3, UpdatedAtUtc = @p2 " +
                                "WHERE Escalation_ID = @p4 AND Status = 'Escalating' AND CurrentStage = @p5",
                                targetStage, nextContact.ParentId, nowUtc, due, item.Escalation_ID, item.CurrentStage);

                            if (affected > 0)
                            {
                                OnAfterStageAdvanceHook?.Invoke(item.Escalation_ID);

                                if (item.CurrentContactUserId.HasValue)
                                {
                                    _db.Database.ExecuteSqlCommand(
                                        "INSERT INTO CryEscalationHistory (Escalation_ID, Alert_ID, Stage, TargetUserId, NotificationSentAtUtc, ActionTaken, ActionAtUtc, IsDeleted) " +
                                        "VALUES (@p0, @p1, @p2, @p3, @p4, 'UnacknowledgedTimeout', @p4, 0)",
                                        item.Escalation_ID, item.Alert_ID, item.CurrentStage, item.CurrentContactUserId.Value, nowUtc);
                                }

                                _db.Database.ExecuteSqlCommand(
                                    "INSERT INTO CryEscalationHistory (Escalation_ID, Alert_ID, Stage, TargetUserId, NotificationSentAtUtc, ActionTaken, ActionAtUtc, IsDeleted) " +
                                    "VALUES (@p0, @p1, @p2, @p3, @p4, 'Notified', NULL, 0)",
                                    item.Escalation_ID, item.Alert_ID, targetStage, nextContact.ParentId, nowUtc);

                                InsertNotification(nextContact.ParentId, "Parent",
                                    $"⚠️ EMERGENCY Cry Video-Call Prompt (Stage {targetStage}): {childName} is crying and prior contact did not respond! Tap to join live nursery monitoring.",
                                    $"CryAlertStage{targetStage}", item.Alert_ID);

                                tx.Commit();
                                advancedCount++;
                            }
                            else
                            {
                                tx.Rollback();
                            }
                            continue;
                        }
                        else
                        {
                            int fallbackStage = Math.Max(sequence.Count + 1, item.CurrentStage + 1);
                            // No eligible contact remains -> advance to Nursery Fallback
                            int affected = _db.Database.ExecuteSqlCommand(
                                "UPDATE CryEscalationState SET CurrentStage = @p0, CurrentContactUserId = NULL, " +
                                "  Status = 'UnacknowledgedFallback', IsFallbackActive = 1, FallbackActivatedAtUtc = @p1, " +
                                "  UpdatedAtUtc = @p1 " +
                                "WHERE Escalation_ID = @p2 AND Status = 'Escalating' AND CurrentStage = @p3",
                                fallbackStage, nowUtc, item.Escalation_ID, item.CurrentStage);

                            if (affected > 0)
                            {
                                OnAfterStageAdvanceHook?.Invoke(item.Escalation_ID);

                                if (item.CurrentContactUserId.HasValue)
                                {
                                    _db.Database.ExecuteSqlCommand(
                                        "INSERT INTO CryEscalationHistory (Escalation_ID, Alert_ID, Stage, TargetUserId, NotificationSentAtUtc, ActionTaken, ActionAtUtc, IsDeleted) " +
                                        "VALUES (@p0, @p1, @p2, @p3, @p4, 'UnacknowledgedTimeout', @p4, 0)",
                                        item.Escalation_ID, item.Alert_ID, item.CurrentStage, item.CurrentContactUserId.Value, nowUtc);
                                }

                                System.Diagnostics.Trace.TraceInformation(
                                    "Stage 5 fallback activated for escalation {0}, alert {1}, child {2}",
                                    item.Escalation_ID, item.Alert_ID, item.Child_ID);

                                // Notify all approved family members linked to this child of fallback activation
                                var familyParents = _db.Database.SqlQuery<int>(
                                    @"SELECT DISTINCT fm.Parent_ID 
                                      FROM FamilyMember fm 
                                      INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID
                                      WHERE fm.Family_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0
                                        AND (
                                            fm.Parent_ID = fa.PrimaryParent_ID
                                            OR EXISTS (SELECT 1 FROM Child c WHERE c.Child_ID = @p1 AND c.Parent_ID = fm.Parent_ID AND c.IsDeleted = 0)
                                            OR EXISTS (SELECT 1 FROM ChildGuardian cg WHERE cg.Child_ID = @p1 AND cg.Parent_ID = fm.Parent_ID AND cg.IsDeleted = 0)
                                        )",
                                    item.Family_ID, item.Child_ID).ToList();

                                foreach (var pid in familyParents)
                                {
                                    InsertNotification(pid, "Parent",
                                        $"🚨 UNACKNOWLEDGED: No contact responded to {childName}'s cry alert. Mother's personal soothing comfort video has been activated.",
                                        "CryAlertFallbackActivated", item.Alert_ID);
                                }

                                tx.Commit();
                                advancedCount++;
                            }
                            else
                            {
                                tx.Rollback();
                            }
                            continue;
                        }
                    }
                }

                return new FamilySweepResultDto
                {
                    ProcessedCount = dueIds.Count,
                    AdvancedCount = advancedCount,
                    ServerTimeUtc = nowUtc,
                    Success = true,
                    Message = $"Processed {dueIds.Count} due cry escalations ({advancedCount} advanced/fallback)."
                };
            }
            finally
            {
                try
                {
                    _db.Database.ExecuteSqlCommand(
                        "EXEC sp_releaseapplock @Resource = 'FamilyEscalationSweeper', @LockOwner = 'Session';");
                }
                catch { }
            }
        }

        public CryEscalationStateDto GetEscalationStatus(Guid alertId, int callerUserId)
        {
            var row = _db.Database.SqlQuery<EscalationStateRow>(
                "SELECT Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                "FROM CryEscalationState WHERE Alert_ID = @p0 AND IsDeleted = 0",
                alertId).FirstOrDefault();

            if (row == null) return null;

            // Authorize: caller must be a family member or child guardian
            ValidateCallerEscalationAccess(row.Family_ID, row.Child_ID, callerUserId);

            // Trigger lazy due check for this item if needed
            if (string.Equals(row.Status, "Escalating", StringComparison.OrdinalIgnoreCase) && row.StageDueAtUtc <= DateTime.UtcNow)
            {
                ProcessDueFamilyEscalations();
                return GetEscalationStatus(alertId, callerUserId);
            }

            return MapEscalationState(row, callerUserId);
        }

        public CryEscalationStateDto GetActiveEscalationForChild(int childId, int callerUserId)
        {
            var row = _db.Database.SqlQuery<EscalationStateRow>(
                "SELECT TOP 1 Escalation_ID, Alert_ID, Child_ID, Job_ID, Family_ID, CurrentStage, CurrentContactUserId, " +
                "       StageStartedAtUtc, StageDueAtUtc, AcknowledgedByUserId, AcknowledgedAtUtc, IsFallbackActive, " +
                "       FallbackActivatedAtUtc, Status, CreatedAtUtc, UpdatedAtUtc " +
                "FROM CryEscalationState " +
                "WHERE Child_ID = @p0 AND Status IN ('Escalating', 'UnacknowledgedFallback') AND IsDeleted = 0 " +
                "ORDER BY Escalation_ID DESC",
                childId).FirstOrDefault();

            if (row == null) return null;

            // Authorize: caller must be a family member or child guardian
            ValidateCallerEscalationAccess(row.Family_ID, row.Child_ID, callerUserId);

            if (string.Equals(row.Status, "Escalating", StringComparison.OrdinalIgnoreCase) && row.StageDueAtUtc <= DateTime.UtcNow)
            {
                ProcessDueFamilyEscalations();
                return GetActiveEscalationForChild(childId, callerUserId);
            }

            return MapEscalationState(row, callerUserId);
        }

        public IEnumerable<CryEscalationHistoryDto> GetEscalationHistory(Guid alertId, int callerUserId)
        {
            if (alertId == Guid.Empty)
                throw new ArgumentException("Alert ID must be provided.", nameof(alertId));
            if (callerUserId <= 0)
                throw new ArgumentException("Caller User ID must be positive.", nameof(callerUserId));

            // Resolve family/child for authorization check using narrow 3-column projection
            var escalationRow = _db.Database.SqlQuery<EscalationScopeRow>(
                "SELECT TOP 1 Escalation_ID, Family_ID, Child_ID FROM CryEscalationState WHERE Alert_ID = @p0 AND IsDeleted = 0",
                alertId).FirstOrDefault();

            if (escalationRow == null) return null;

            // Authorize: caller must be a family member or child guardian
            ValidateCallerEscalationAccess(escalationRow.Family_ID, escalationRow.Child_ID, callerUserId);

            var rows = _db.Database.SqlQuery<EscalationHistoryWithUserRow>(
                @"SELECT h.History_ID, h.Escalation_ID, h.Alert_ID, h.Stage, h.TargetUserId, 
                         h.NotificationSentAtUtc, h.ActionTaken, h.ActionAtUtc,
                         ISNULL(p.FullName, 'System Fallback') AS TargetUserName,
                         ISNULL(cg.Relation, ISNULL(fm.Relation, 'System')) AS TargetUserRelation
                  FROM CryEscalationHistory h
                  LEFT JOIN Parent p ON p.Parent_ID = h.TargetUserId
                  LEFT JOIN CryEscalationState s ON s.Escalation_ID = h.Escalation_ID
                  LEFT JOIN ChildGuardian cg ON cg.Child_ID = s.Child_ID AND cg.Parent_ID = h.TargetUserId AND cg.IsDeleted = 0
                  LEFT JOIN FamilyMember fm ON fm.Family_ID = s.Family_ID AND fm.Parent_ID = h.TargetUserId AND fm.IsDeleted = 0
                  WHERE h.Alert_ID = @p0 AND h.IsDeleted = 0
                  ORDER BY h.History_ID ASC",
                alertId).ToList();

            return rows.Select(r => new CryEscalationHistoryDto
            {
                HistoryId = r.History_ID,
                EscalationId = r.Escalation_ID,
                AlertId = r.Alert_ID,
                Stage = r.Stage,
                TargetUserId = r.TargetUserId,
                TargetUserName = r.TargetUserName,
                TargetUserRelation = r.TargetUserRelation,
                NotificationSentAtUtc = r.NotificationSentAtUtc,
                ActionTaken = r.ActionTaken,
                ActionAtUtc = r.ActionAtUtc
            }).ToList();
        }

        private CryEscalationStateDto MapEscalationState(EscalationStateRow row, int callerUserId)
        {
            var child = _db.Children.FirstOrDefault(c => c.Child_ID == row.Child_ID);
            var contact = row.CurrentContactUserId.HasValue ? _db.Parents.FirstOrDefault(p => p.Parent_ID == row.CurrentContactUserId.Value) : null;
            var ack = row.AcknowledgedByUserId.HasValue ? _db.Parents.FirstOrDefault(p => p.Parent_ID == row.AcknowledgedByUserId.Value) : null;

            // Check if active soothing media exists for this child
            var mediaRow = _db.Database.SqlQuery<int?>(
                "SELECT SoothingMedia_ID FROM ChildSoothingMedia WHERE Child_ID = @p0 AND IsActive = 1 AND IsDeleted = 0",
                row.Child_ID).FirstOrDefault();

            return new CryEscalationStateDto
            {
                EscalationId = row.Escalation_ID,
                AlertId = row.Alert_ID,
                ChildId = row.Child_ID,
                ChildName = child?.ChildName ?? "Child",
                JobId = row.Job_ID,
                FamilyId = row.Family_ID,
                CurrentStage = row.CurrentStage,
                CurrentContactUserId = row.CurrentContactUserId,
                CurrentContactName = contact?.FullName,
                StageStartedAtUtc = row.StageStartedAtUtc,
                StageDueAtUtc = row.StageDueAtUtc,
                AcknowledgedByUserId = row.AcknowledgedByUserId,
                AcknowledgedByName = ack?.FullName,
                AcknowledgedAtUtc = row.AcknowledgedAtUtc,
                IsFallbackActive = row.IsFallbackActive,
                FallbackActivatedAtUtc = row.FallbackActivatedAtUtc,
                Status = row.Status,
                CreatedAtUtc = row.CreatedAtUtc,
                UpdatedAtUtc = row.UpdatedAtUtc,
                CanCurrentCallerAcknowledge = (row.Status == "Escalating" || row.Status == "UnacknowledgedFallback")
                    && HasAcknowledgePermission(row.Family_ID, row.Child_ID, callerUserId),
                HasSoothingMedia = mediaRow.HasValue && mediaRow.Value > 0,
                SoothingMediaUrl = (mediaRow.HasValue && mediaRow.Value > 0) ? $"/api/family/children/{row.Child_ID}/soothing-media/stream" : null,
                CallPromptStatus = row.Status == "Escalating"
                    ? "Prompted"
                    : row.Status == "UnacknowledgedFallback"
                        ? "TimedOutToFallback"
                        : row.Status,
                IsVideoCallConnected = false
            };
        }

        private void InsertNotification(int userId, string role, string message, string type, Guid? alertId = null)
        {
            try
            {
                // F-05: Message text must remain clean, user-visible copy without internal correlation IDs or [Alert:...] tags.
                string finalMessage = message;

                if (alertId.HasValue && alertId.Value != Guid.Empty)
                {
                    // Deduplicate against recent notifications within 5 minutes for this user, alert, and type
                    // Join with CryEscalationHistory for this Alert_ID to correlate event identity without polluting visible text
                    int alreadyNotified = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1) 
                          FROM Notification n
                          INNER JOIN CryEscalationHistory h ON h.TargetUserId = n.UserID AND h.Alert_ID = @p0
                          WHERE n.UserID = @p1 AND n.Type = @p2 AND n.IsDeleted = 0
                            AND ABS(DATEDIFF(second, n.CreatedAt, h.NotificationSentAtUtc)) <= 60",
                        alertId.Value, userId, type).FirstOrDefault();

                    if (alreadyNotified > 0)
                    {
                        return;
                    }
                }
                else
                {
                    int existingRecent = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1) FROM Notification 
                          WHERE UserID = @p0 AND Type = @p1 AND Message = @p2 AND IsDeleted = 0 
                            AND CreatedAt >= DATEADD(minute, -5, GETDATE())",
                        userId, type, finalMessage).FirstOrDefault();

                    if (existingRecent > 0)
                    {
                        return;
                    }
                }

                _db.Database.ExecuteSqlCommand(
                    "INSERT INTO Notification (UserID, UserRole, Message, IsRead, CreatedAt, Type, IsDeleted) " +
                    "VALUES (@p0, @p1, @p2, 0, GETDATE(), @p3, 0)",
                    userId, role, finalMessage, type);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Failed to insert notification: {0}", ex.Message);
            }
        }

        public int ResolveFamilyTimeoutSeconds(int familyId)
        {
            if (familyId <= 0) return DefaultStageTimeoutSeconds;

            int primaryParentId = _db.Database.SqlQuery<int>(
                "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                familyId).FirstOrDefault();

            if (primaryParentId <= 0) return DefaultStageTimeoutSeconds;

            int? timeout = _db.Database.SqlQuery<int?>(
                "SELECT EmergencyTimeoutSeconds FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                familyId, primaryParentId).FirstOrDefault();

            if (timeout.HasValue && timeout.Value >= 15 && timeout.Value <= 180)
            {
                return timeout.Value;
            }

            return DefaultStageTimeoutSeconds;
        }

        private bool HasAcknowledgePermission(int familyId, int childId, int callerUserId, string status = null, int? currentContactUserId = null)
        {
            if (callerUserId <= 0 || childId <= 0) return false;

            // 1. Direct primary parent (Child.Parent_ID) or Primary ChildGuardian
            int isPrimary = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM Child c WHERE c.Child_ID = @p0 AND c.IsDeleted = 0 AND " +
                "(c.Parent_ID = @p1 OR EXISTS (SELECT 1 FROM ChildGuardian cg WHERE cg.Child_ID = c.Child_ID AND cg.Parent_ID = @p1 AND cg.IsPrimary = 1 AND cg.IsDeleted = 0))",
                childId, callerUserId).Single();
            if (isPrimary > 0) return true;

            // 2. Approved CoParent for this child
            int isCoParent = _db.Database.SqlQuery<int>(
                @"SELECT COUNT(1) FROM FamilyMember fm
                  INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                  INNER JOIN ChildGuardian cg ON cg.Child_ID = @p0 AND cg.Parent_ID = fm.Parent_ID AND cg.IsDeleted = 0
                  WHERE fm.Parent_ID = @p1 AND fm.MemberRole = 'CoParent' AND fm.Status = 'Approved' AND fm.IsDeleted = 0
                    AND (@p2 <= 0 OR fm.Family_ID = @p2)",
                childId, callerUserId, familyId).Single();
            if (isCoParent > 0) return true;

            // 3. Emergency Guardian: may acknowledge ONLY when they are the currently notified
            //    active escalation contact (kept strictly separate from CanApprovePause).
            bool isActiveEscalation = string.Equals(status, "Escalating", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "UnacknowledgedFallback", StringComparison.OrdinalIgnoreCase);
            if (isActiveEscalation && currentContactUserId.HasValue && currentContactUserId.Value == callerUserId)
            {
                int isAssignedGuardian = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                    childId, callerUserId).Single();
                if (isAssignedGuardian > 0) return true;
            }

            return false;
        }

        private void ValidateCallerEscalationAccess(int familyId, int childId, int callerUserId)
        {
            if (callerUserId <= 0 || childId <= 0)
                throw new UnauthorizedAccessException("You are not authorized to access this escalation record.");

            // 1. Direct child owner (Child.Parent_ID)
            int isChildOwner = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM Child WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                childId, callerUserId).Single();
            if (isChildOwner > 0) return;

            // 2. Authorized ChildGuardian for this specific child
            int isGuardian = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                childId, callerUserId).Single();
            if (isGuardian > 0) return;

            // 3. Family primary parent — only when the family is verified to be associated with this child
            if (familyId > 0)
            {
                int isFamilyAuthorized = _db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1)
                      FROM FamilyAccount fa
                      WHERE fa.Family_ID = @p0 AND fa.IsDeleted = 0
                        AND EXISTS (
                            SELECT 1 FROM Child c
                            WHERE c.Child_ID = @p1 AND c.IsDeleted = 0
                              AND (c.Parent_ID = fa.PrimaryParent_ID
                                   OR EXISTS (
                                       SELECT 1 FROM ChildGuardian cg
                                       WHERE cg.Child_ID = c.Child_ID AND cg.Parent_ID = fa.PrimaryParent_ID AND cg.IsDeleted = 0
                                   ))
                        )
                        AND fa.PrimaryParent_ID = @p2",
                    familyId, childId, callerUserId).Single();

                if (isFamilyAuthorized > 0) return;
            }

            throw new UnauthorizedAccessException("You are not authorized to access this escalation record.");
        }

        private List<SequenceContact> BuildEscalationSequence(int familyId, int childId, int? childOwnerParentId)
        {
            var sequence = new List<SequenceContact>();
            var seenParentIds = new HashSet<int>();

            using (var familyService = new FamilyService(_db, ownsContext: false))
            {
                var parents = familyService.ResolveParentContactsForChild(familyId, childId, childOwnerParentId);
                foreach (var p in parents)
                {
                    if (seenParentIds.Add(p.ParentId))
                    {
                        sequence.Add(new SequenceContact
                        {
                            ParentId = p.ParentId,
                            TimeoutSeconds = p.TimeoutSeconds
                        });
                    }
                }
            }

            var guardians = _db.Database.SqlQuery<EmergencyContactRow>(
                @"SELECT cg.Parent_ID, cg.Relation, cg.EmergencyPriority, cg.EmergencyTimeoutSeconds
                  FROM dbo.ChildGuardian cg
                  WHERE cg.Child_ID = @p0
                    AND cg.IsDeleted = 0
                    AND cg.IsPrimary = 0
                    AND cg.EmergencyPriority IS NOT NULL
                    AND cg.EmergencyPriority >= 1
                    AND cg.Relation NOT IN ('Mother', 'Father', 'CoParent', 'Parent')
                    AND NOT EXISTS (
                        SELECT 1
                        FROM dbo.FamilyMember fm
                        INNER JOIN dbo.FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                        WHERE fm.Parent_ID = cg.Parent_ID
                          AND fm.MemberRole IN ('Primary', 'CoParent')
                          AND fm.Status = 'Approved'
                          AND fm.IsDeleted = 0
                          AND (@p1 <= 0 OR fm.Family_ID = @p1)
                    )
                  ORDER BY cg.EmergencyPriority ASC, cg.ChildGuardian_ID ASC",
                childId, familyId).ToList();

            foreach (var g in guardians)
            {
                if (seenParentIds.Add(g.Parent_ID))
                {
                    int timeout = (g.EmergencyTimeoutSeconds >= 15 && g.EmergencyTimeoutSeconds <= 180)
                        ? g.EmergencyTimeoutSeconds
                        : DefaultStageTimeoutSeconds;

                    sequence.Add(new SequenceContact
                    {
                        ParentId = g.Parent_ID,
                        TimeoutSeconds = timeout
                    });
                }
            }

            return sequence;
        }

        private class SequenceContact
        {
            public int ParentId { get; set; }
            public int TimeoutSeconds { get; set; }
        }

        public void Dispose()
        {
            if (_ownsContext)
            {
                _db.Dispose();
            }
        }

        private class EscalationScopeRow
        {
            public int Escalation_ID { get; set; }
            public int Family_ID { get; set; }
            public int Child_ID { get; set; }
        }

        private class EscalationStateRow
        {
            public int Escalation_ID { get; set; }
            public Guid Alert_ID { get; set; }
            public int Child_ID { get; set; }
            public int? Job_ID { get; set; }
            public int Family_ID { get; set; }
            public int CurrentStage { get; set; }
            public int? CurrentContactUserId { get; set; }
            public DateTime StageStartedAtUtc { get; set; }
            public DateTime StageDueAtUtc { get; set; }
            public int? AcknowledgedByUserId { get; set; }
            public DateTime? AcknowledgedAtUtc { get; set; }
            public bool IsFallbackActive { get; set; }
            public DateTime? FallbackActivatedAtUtc { get; set; }
            public string Status { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public DateTime UpdatedAtUtc { get; set; }
        }

        private class EmergencyContactRow
        {
            public int Parent_ID { get; set; }
            public string Relation { get; set; }
            public int EmergencyPriority { get; set; }
            public int EmergencyTimeoutSeconds { get; set; }
        }

        private class EscalationHistoryWithUserRow
        {
            public int History_ID { get; set; }
            public int Escalation_ID { get; set; }
            public Guid Alert_ID { get; set; }
            public int Stage { get; set; }
            public int TargetUserId { get; set; }
            public DateTime NotificationSentAtUtc { get; set; }
            public string ActionTaken { get; set; }
            public DateTime? ActionAtUtc { get; set; }
            public string TargetUserName { get; set; }
            public string TargetUserRelation { get; set; }
        }
    }
}




