using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using WebApplication2.DTOs;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class ConflictException : Exception
    {
        public ConflictException(string message) : base(message) { }
    }

    public class RateLimitLockoutException : Exception
    {
        public int RetryAfterSeconds { get; }

        public RateLimitLockoutException(string message, int retryAfterSeconds = 900) : base(message)
        {
            RetryAfterSeconds = retryAfterSeconds;
        }
    }

    public class FamilyService : IFamilyService, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        private const int MaxEmergencyAlternatives = 3;

        public FamilyService() : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true)
        {
        }

        public FamilyService(BabySitterBooking_and_BabyMinderEntities db, bool ownsContext = false)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
        }

        // =================================================================
        // PHASE 2 READ-ONLY ACCOUNT LOOKUP
        // =================================================================

        public FamilyAccountDto GetFamilyAccount(int parentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            // 1. Is caller primary parent of an active family?
            var primaryFamily = _db.Database.SqlQuery<FamilyAccountRow>(
                "SELECT Family_ID, PrimaryParent_ID, FamilyName, LinkingCode, CodeCreatedAtUtc, CodeExpiresAtUtc, IsCodeActive, CreatedAtUtc " +
                "FROM FamilyAccount WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                parentId).FirstOrDefault();

            if (primaryFamily != null)
            {
                var dto = MapFamilyAccount(primaryFamily);
                dto.HasFamily = true;
                return dto;
            }

            // 2. Is caller an approved member of another active family?
            var memberRow = _db.Database.SqlQuery<FamilyMemberRow>(
                "SELECT FamilyMember_ID, Family_ID, Parent_ID, Relation, Status, RequestedAtUtc, DecidedAtUtc, DecidedByParent_ID, " +
                "       IsEmergencyContact, EmergencyPriority, EmergencyTimeoutSeconds, CreatedAtUtc, IsDeleted " +
                "FROM FamilyMember WHERE Parent_ID = @p0 AND Status = 'Approved' AND IsDeleted = 0",
                parentId).FirstOrDefault();

            if (memberRow != null)
            {
                var joinedFamily = _db.Database.SqlQuery<FamilyAccountRow>(
                    "SELECT Family_ID, PrimaryParent_ID, FamilyName, LinkingCode, CodeCreatedAtUtc, CodeExpiresAtUtc, IsCodeActive, CreatedAtUtc " +
                    "FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                    memberRow.Family_ID).FirstOrDefault();

                if (joinedFamily != null)
                {
                    var dto = MapFamilyAccount(joinedFamily);
                    dto.HasFamily = true;
                    return dto;
                }
            }

            // Caller is not in any active family -> read-only response, do not auto-create
            return new FamilyAccountDto
            {
                HasFamily = false
            };
        }

        public FamilyAccountDto GetOrCreateFamily(int parentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            var account = GetFamilyAccount(parentId);
            if (account.HasFamily)
            {
                return account;
            }

            // Neither -> create a new family account for this primary parent
            var parent = _db.Parents.FirstOrDefault(p => p.Parent_ID == parentId && !p.IsDeleted);
            if (parent == null)
                throw new KeyNotFoundException("Parent account not found.");

            string familyName = (!string.IsNullOrWhiteSpace(parent.FullName) ? parent.FullName.Trim() : "Family") + " Family";
            string linkingCode = GenerateUniqueLinkingCode();
            var nowUtc = DateTime.UtcNow;
            var expiresUtc = nowUtc.AddDays(30);

            int familyId = _db.Database.SqlQuery<int>(
                "INSERT INTO FamilyAccount (PrimaryParent_ID, FamilyName, LinkingCode, CodeCreatedAtUtc, CodeExpiresAtUtc, IsCodeActive, CreatedAtUtc, IsDeleted) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4, 0, @p3, 0); " +
                "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                parentId, familyName, linkingCode, nowUtc, expiresUtc).Single();

            _db.Database.ExecuteSqlCommand(
                "INSERT INTO FamilyMember (Family_ID, Parent_ID, Relation, MemberRole, Status, RequestedAtUtc, DecidedAtUtc, DecidedByParent_ID, " +
                "                          IsEmergencyContact, EmergencyPriority, EmergencyTimeoutSeconds, CreatedAtUtc, IsDeleted) " +
                "VALUES (@p0, @p1, 'Mother', 'Primary', 'Approved', @p2, @p2, @p1, 0, NULL, 30, @p2, 0);",
                familyId, parentId, nowUtc);

            var createdRow = new FamilyAccountRow
            {
                Family_ID = familyId,
                PrimaryParent_ID = parentId,
                FamilyName = familyName,
                LinkingCode = linkingCode,
                CodeCreatedAtUtc = nowUtc,
                CodeExpiresAtUtc = expiresUtc,
                IsCodeActive = false,
                CreatedAtUtc = nowUtc
            };

            var dto = MapFamilyAccount(createdRow);
            dto.HasFamily = true;
            return dto;
        }

        // =================================================================
        // PHASE 2 PARENT PAIRING CODE OPERATIONS
        // =================================================================

        public PairingCodeCreatedDto CreatePairingCode(int initiatorParentId, List<int> sharedChildIds)
        {
            if (initiatorParentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(initiatorParentId));
            if (sharedChildIds == null || sharedChildIds.Count == 0)
                throw new ArgumentException("At least one child must be selected for sharing.", nameof(sharedChildIds));

            sharedChildIds = sharedChildIds.Distinct().OrderBy(id => id).ToList();

            // Verify all selected children belong to caller (either Child.Parent_ID = caller or ChildGuardian.IsPrimary = 1)
            foreach (int childId in sharedChildIds)
            {
                int owned = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM Child c WHERE c.Child_ID = @p0 AND c.IsDeleted = 0 AND " +
                    "(c.Parent_ID = @p1 OR EXISTS (SELECT 1 FROM ChildGuardian cg WHERE cg.Child_ID = c.Child_ID AND cg.Parent_ID = @p1 AND cg.IsPrimary = 1 AND cg.IsDeleted = 0))",
                    childId, initiatorParentId).Single();

                if (owned == 0)
                    throw new UnauthorizedAccessException($"You do not have primary ownership of child ID {childId}.");
            }

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                // Level 2 lock: ParentMembership:{initiatorParentId}
                int rc = AcquireLock($"ParentMembership:{initiatorParentId}", "Exclusive");
                if (rc < 0)
                    throw new ConflictException("Could not acquire membership lock. Please retry.");

                // Check if caller is an approved co-parent or secondary member in another family
                var secondaryMembership = _db.Database.SqlQuery<int?>(
                    "SELECT fm.Family_ID FROM FamilyMember fm " +
                    "INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0 " +
                    "WHERE fm.Parent_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0 AND fa.PrimaryParent_ID != @p0",
                    initiatorParentId).FirstOrDefault();

                if (secondaryMembership.HasValue)
                    throw new UnauthorizedAccessException("Only the primary family owner may generate pairing codes.");

                // Check if caller already has an approved co-parent in their family
                var existingFamilyId = _db.Database.SqlQuery<int?>(
                    "SELECT Family_ID FROM FamilyAccount WITH (UPDLOCK, HOLDLOCK) WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                    initiatorParentId).FirstOrDefault();

                int familyId;
                if (existingFamilyId.HasValue)
                {
                    familyId = existingFamilyId.Value;
                    int existingCoParentCount = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                        "WHERE Family_ID = @p0 AND MemberRole = 'CoParent' AND Status = 'Approved' AND IsDeleted = 0",
                        familyId).Single();

                    if (existingCoParentCount > 0)
                        throw new ConflictException("Your family already has an active co-parent.");

                    // Code rotation: invalidate any existing unredeemed code from this family
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE ParentPairingCode SET IsRevoked = 1 WHERE Family_ID = @p0 AND RedeemedAtUtc IS NULL AND IsRevoked = 0",
                        familyId);
                }
                else
                {
                    // Lazily create FamilyAccount for caller
                    var parent = _db.Parents.FirstOrDefault(p => p.Parent_ID == initiatorParentId && !p.IsDeleted);
                    if (parent == null)
                        throw new KeyNotFoundException("Parent account not found.");

                    string familyName = (!string.IsNullOrWhiteSpace(parent.FullName) ? parent.FullName.Trim() : "Family") + " Family";
                    string legacyCode = GenerateUniqueLinkingCode();
                    var now = DateTime.UtcNow;

                    familyId = _db.Database.SqlQuery<int>(
                        "INSERT INTO FamilyAccount (PrimaryParent_ID, FamilyName, LinkingCode, CodeCreatedAtUtc, CodeExpiresAtUtc, IsCodeActive, CreatedAtUtc, IsDeleted) " +
                        "VALUES (@p0, @p1, @p2, @p3, @p4, 0, @p3, 0); " +
                        "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        initiatorParentId, familyName, legacyCode, now, now.AddDays(30)).Single();

                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO FamilyMember (Family_ID, Parent_ID, Relation, MemberRole, Status, RequestedAtUtc, DecidedAtUtc, DecidedByParent_ID, " +
                        "                          IsEmergencyContact, EmergencyPriority, EmergencyTimeoutSeconds, CreatedAtUtc, IsDeleted) " +
                        "VALUES (@p0, @p1, 'Mother', 'Primary', 'Approved', @p2, @p2, @p1, 0, NULL, 30, @p2, 0);",
                        familyId, initiatorParentId, now);
                }

                string plainCode = GeneratePairingCode();
                string normalized = plainCode.Replace("-", "").ToUpperInvariant();
                string codeHash = ComputeSha256Hash(normalized);
                var nowUtc = DateTime.UtcNow;
                // Five-minute TTL for pairing codes as required by the owner
                var expiresAtUtc = nowUtc.AddMinutes(5);
                string sharedChildIdsStr = string.Join(",", sharedChildIds);

                _db.Database.ExecuteSqlCommand(
                    "INSERT INTO ParentPairingCode (Family_ID, InitiatorParent_ID, CodeHash, SharedChildIds, CreatedAtUtc, ExpiresAtUtc, RedeemedAtUtc, RedeemedByParent_ID, IsRevoked, AttemptCount) " +
                    "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, NULL, NULL, 0, 0)",
                    familyId, initiatorParentId, codeHash, sharedChildIdsStr, nowUtc, expiresAtUtc);

                tx.Commit();

                return new PairingCodeCreatedDto
                {
                    Code = plainCode,
                    ExpiresAtUtc = expiresAtUtc,
                    SharedChildIds = sharedChildIds
                };
            }
        }

        public PairingCodePreviewDto ValidatePairingCode(string code, int callerParentId)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Pairing code is required.", nameof(code));
            if (callerParentId <= 0)
                throw new ArgumentException("Caller ID must be positive.", nameof(callerParentId));

            var nowUtc = DateTime.UtcNow;

            // 1. Rate limiting check
            var rateLimit = _db.Database.SqlQuery<RateLimitRow>(
                "SELECT Parent_ID, FailedCount, WindowStartUtc, LockedUntilUtc FROM ParentPairingRateLimit WHERE Parent_ID = @p0",
                callerParentId).FirstOrDefault();

            if (rateLimit != null && rateLimit.LockedUntilUtc.HasValue && rateLimit.LockedUntilUtc.Value > nowUtc)
            {
                throw new RateLimitLockoutException("Too many failed pairing attempts. Please try again later.");
            }

            string normalized = code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
            string codeHash = ComputeSha256Hash(normalized);

            var codeRow = _db.Database.SqlQuery<ParentPairingCodeRow>(
                "SELECT ParentPairingCode_ID, Family_ID, InitiatorParent_ID, CodeHash, SharedChildIds, CreatedAtUtc, ExpiresAtUtc, RedeemedAtUtc, IsRevoked, AttemptCount " +
                "FROM ParentPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL",
                codeHash).FirstOrDefault();

            if (codeRow == null || codeRow.ExpiresAtUtc <= nowUtc)
            {
                if (codeRow == null)
                {
                    int isEmergencyCode = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(1) FROM dbo.MonitoringPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                        codeHash, nowUtc).Single();
                    if (isEmergencyCode > 0)
                    {
                        throw new InvalidOperationException("This invitation code is for Emergency Guardian access, not Co-Parent pairing.");
                    }
                }

                RecordRateLimitFailure(callerParentId, nowUtc);
                if (codeRow != null)
                {
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE ParentPairingCode SET AttemptCount = AttemptCount + 1, IsRevoked = CASE WHEN AttemptCount + 1 >= 5 THEN 1 ELSE IsRevoked END " +
                        "WHERE ParentPairingCode_ID = @p0", codeRow.ParentPairingCode_ID);
                }
                throw new InvalidOperationException("The pairing code is invalid or expired.");
            }

            if (codeRow.InitiatorParent_ID == callerParentId)
            {
                throw new InvalidOperationException("You cannot accept your own pairing code.");
            }

            // Success - parse shared children
            var childIds = codeRow.SharedChildIds.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                  .Select(s => int.Parse(s.Trim()))
                                  .ToList();

            var sharedChildren = new List<SharedChildPreviewDto>();
            foreach (int cid in childIds)
            {
                var child = _db.Children.FirstOrDefault(c => c.Child_ID == cid && !c.IsDeleted);
                sharedChildren.Add(new SharedChildPreviewDto
                {
                    ChildId = cid,
                    ChildName = child?.ChildName ?? "Child"
                });
            }

            var initiator = _db.Parents.FirstOrDefault(p => p.Parent_ID == codeRow.InitiatorParent_ID && !p.IsDeleted);
            string initiatorName = initiator?.FullName ?? "Parent";

            // Existing guardian relationships for caller
            var existingGuardians = _db.Database.SqlQuery<ChildGuardianPreviewRow>(
                "SELECT Child_ID, Relation FROM ChildGuardian WHERE Parent_ID = @p0 AND IsDeleted = 0 AND Child_ID IN (" + string.Join(",", childIds) + ")",
                callerParentId).ToList();

            var existingUpgrades = existingGuardians.Select(g => new ExistingGuardianUpgradePreviewDto
            {
                ChildId = g.Child_ID,
                CurrentRelation = g.Relation ?? "Guardian",
                WillUpgradeTo = "CoParent"
            }).ToList();

            // Check if caller has an existing solo family
            var soloFamilyId = _db.Database.SqlQuery<int?>(
                "SELECT Family_ID FROM FamilyAccount WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                callerParentId).FirstOrDefault();

            bool requiresRetirement = false;
            if (soloFamilyId.HasValue)
            {
                int otherMembers = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID != @p1 AND IsDeleted = 0",
                    soloFamilyId.Value, callerParentId).Single();

                if (otherMembers == 0)
                {
                    requiresRetirement = true;
                }
            }

            return new PairingCodePreviewDto
            {
                Valid = true,
                ExpiresAtUtc = codeRow.ExpiresAtUtc,
                InitiatorName = initiatorName,
                SharedChildren = sharedChildren,
                ExistingGuardianUpgrades = existingUpgrades,
                RequiresSoloFamilyRetirement = requiresRetirement,
                SoloFamilyId = requiresRetirement ? soloFamilyId : null
            };
        }

        public PairingAcceptedResultDto AcceptPairingCode(
            string code,
            List<int> acceptedChildIds,
            bool confirm,
            bool confirmUpgradeExistingGuardians,
            int joinerParentId)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Pairing code is required.", nameof(code));
            if (!confirm)
                throw new ArgumentException("Confirmation is required to link accounts.", nameof(confirm));
            if (acceptedChildIds == null || acceptedChildIds.Count == 0)
                throw new ArgumentException("Accepted children list is required.", nameof(acceptedChildIds));
            if (joinerParentId <= 0)
                throw new ArgumentException("Joiner parent ID must be positive.", nameof(joinerParentId));

            string normalized = code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
            string codeHash = ComputeSha256Hash(normalized);
            var nowUtc = DateTime.UtcNow;

            CheckRateLimitLockout(joinerParentId, nowUtc);

            var initialCode = _db.Database.SqlQuery<ParentPairingCodeRow>(
                "SELECT ParentPairingCode_ID, Family_ID, InitiatorParent_ID, CodeHash, SharedChildIds, CreatedAtUtc, ExpiresAtUtc, RedeemedAtUtc, IsRevoked, AttemptCount " +
                "FROM ParentPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL",
                codeHash).FirstOrDefault();

            if (initialCode == null || initialCode.ExpiresAtUtc <= nowUtc)
            {
                if (initialCode == null)
                {
                    int isEmergencyCode = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(1) FROM dbo.MonitoringPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                        codeHash, nowUtc).Single();
                    if (isEmergencyCode > 0)
                    {
                        throw new InvalidOperationException("This invitation code is for Emergency Guardian access and cannot be redeemed as a Co-Parent code.");
                    }
                }

                RecordRateLimitFailure(joinerParentId, nowUtc);
                throw new InvalidOperationException("The pairing code is invalid or expired.");
            }

            if (initialCode.InitiatorParent_ID == joinerParentId)
            {
                throw new InvalidOperationException("You cannot accept your own pairing code.");
            }

            int initiatorParentId = initialCode.InitiatorParent_ID;
            int targetFamilyId = initialCode.Family_ID;
            int? candidateSoloFamilyId = _db.Database.SqlQuery<int?>(
                "SELECT Family_ID FROM FamilyAccount WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                joinerParentId).FirstOrDefault();

            int retryCount = 0;
            const int maxRetries = 3;

            while (true)
            {
                using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
                {
                    try
                    {
                        // Level 1: Acquire FamilyEscalationLock in ascending Family_ID order
                        var candidateFamilyIds = new List<int> { targetFamilyId };
                        if (candidateSoloFamilyId.HasValue) candidateFamilyIds.Add(candidateSoloFamilyId.Value);

                        foreach (int fid in candidateFamilyIds.Distinct().OrderBy(id => id))
                        {
                            int rc1 = AcquireLock($"FamilyEscalationLock:{fid}", "Exclusive");
                            if (rc1 < 0) throw new ConflictException("Could not acquire family escalation lock. Please retry.");
                        }

                        // Level 2: Acquire ParentMembership in ascending Parent_ID order
                        int pMin = Math.Min(initiatorParentId, joinerParentId);
                        int pMax = Math.Max(initiatorParentId, joinerParentId);

                        int rc2 = AcquireLock($"ParentMembership:{pMin}", "Exclusive");
                        if (rc2 < 0) throw new ConflictException("Could not acquire membership lock. Please retry.");

                        if (pMin != pMax)
                        {
                            int rc3 = AcquireLock($"ParentMembership:{pMax}", "Exclusive");
                            if (rc3 < 0) throw new ConflictException("Could not acquire membership lock. Please retry.");
                        }

                        // Re-read actual memberships under lock
                        int actualInitiatorFamily = _db.Database.SqlQuery<int>(
                            "SELECT Family_ID FROM FamilyAccount WITH (UPDLOCK, HOLDLOCK) WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                            initiatorParentId).FirstOrDefault();

                        int? actualJoinerSoloFamily = _db.Database.SqlQuery<int?>(
                            "SELECT Family_ID FROM FamilyAccount WITH (UPDLOCK, HOLDLOCK) WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                            joinerParentId).FirstOrDefault();

                        if (actualInitiatorFamily != targetFamilyId || actualJoinerSoloFamily != candidateSoloFamilyId)
                        {
                            tx.Rollback();
                            retryCount++;
                            if (retryCount >= maxRetries)
                                throw new ConflictException("Family membership state changed concurrently. Please retry.");

                            targetFamilyId = actualInitiatorFamily;
                            candidateSoloFamilyId = actualJoinerSoloFamily;
                            continue;
                        }

                        // Under lock: Re-query code
                        var codeRow = _db.Database.SqlQuery<ParentPairingCodeRow>(
                            "SELECT ParentPairingCode_ID, Family_ID, InitiatorParent_ID, CodeHash, SharedChildIds, CreatedAtUtc, ExpiresAtUtc, RedeemedAtUtc, IsRevoked, AttemptCount " +
                            "FROM ParentPairingCode WITH (UPDLOCK, HOLDLOCK) WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL",
                            codeHash).FirstOrDefault();

                        if (codeRow == null || codeRow.ExpiresAtUtc <= nowUtc)
                        {
                            throw new ConflictException("Code has already been redeemed or expired.");
                        }

                        // Check exact child set equality
                        var expectedChildIds = codeRow.SharedChildIds.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                                                      .Select(s => int.Parse(s.Trim()))
                                                      .OrderBy(id => id)
                                                      .ToList();

                        var sortedAccepted = acceptedChildIds.OrderBy(id => id).ToList();
                        if (!expectedChildIds.SequenceEqual(sortedAccepted))
                        {
                            throw new InvalidOperationException("Accepted children must match proposed children exactly.");
                        }

                        // Check existing guardian upgrade confirmation
                        var existingGuardians = _db.Database.SqlQuery<int>(
                            "SELECT Child_ID FROM ChildGuardian WITH (UPDLOCK, HOLDLOCK) WHERE Parent_ID = @p0 AND IsDeleted = 0 AND Child_ID IN (" + string.Join(",", expectedChildIds) + ")",
                            joinerParentId).ToList();

                        if (existingGuardians.Count > 0 && !confirmUpgradeExistingGuardians)
                        {
                            throw new InvalidOperationException("Confirmation required for upgrading existing guardian relationships.");
                        }

                        // Check if joiner is already an approved member of another family
                        var existingApprovedOtherFamily = _db.Database.SqlQuery<int?>(
                            "SELECT fm.Family_ID FROM FamilyMember fm WITH (UPDLOCK, HOLDLOCK) " +
                            "INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0 " +
                            "WHERE fm.Parent_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0",
                            joinerParentId).FirstOrDefault();

                        if (existingApprovedOtherFamily.HasValue && (!candidateSoloFamilyId.HasValue || existingApprovedOtherFamily.Value != candidateSoloFamilyId.Value))
                        {
                            throw new ConflictException("You already belong to an active family.");
                        }

                        // Solo family retirement if present
                        int? retiredSoloFamilyId = null;
                        if (candidateSoloFamilyId.HasValue)
                        {
                            int soloFamId = candidateSoloFamilyId.Value;

                            int otherMembers = _db.Database.SqlQuery<int>(
                                "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                                "WHERE Family_ID = @p0 AND Parent_ID != @p1 AND IsDeleted = 0",
                                soloFamId, joinerParentId).Single();

                            if (otherMembers > 0)
                                throw new ConflictException("You are the primary parent of an active family with members. Disband or transfer your family before joining another family.");

                            int activeEscalations = _db.Database.SqlQuery<int>(
                                "SELECT COUNT(*) FROM CryEscalationState WITH (UPDLOCK, HOLDLOCK) " +
                                "WHERE Family_ID = @p0 AND Status IN ('Escalating', 'UnacknowledgedFallback') AND IsDeleted = 0",
                                soloFamId).Single();

                            if (activeEscalations > 0)
                                throw new ConflictException("Cannot join another family while a baby cry escalation is active in your family.");

                            // Invalidate codes under solo family
                            _db.Database.ExecuteSqlCommand(
                                "UPDATE ParentPairingCode SET IsRevoked = 1 WHERE Family_ID = @p0 AND RedeemedAtUtc IS NULL AND IsRevoked = 0",
                                soloFamId);

                            // Soft-delete solo family shell
                            _db.Database.ExecuteSqlCommand(
                                "UPDATE FamilyAccount SET IsDeleted = 1, IsCodeActive = 0 WHERE Family_ID = @p0",
                                soloFamId);

                            // Soft-delete primary member row in solo family
                            _db.Database.ExecuteSqlCommand(
                                "UPDATE FamilyMember SET IsDeleted = 1, Status = 'Retired' WHERE Family_ID = @p0 AND Parent_ID = @p1",
                                soloFamId, joinerParentId);

                            retiredSoloFamilyId = soloFamId;
                        }

                        // Redeem code
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE ParentPairingCode SET RedeemedAtUtc = @p0, RedeemedByParent_ID = @p1 WHERE ParentPairingCode_ID = @p2",
                            nowUtc, joinerParentId, codeRow.ParentPairingCode_ID);

                        // Add joiner as Approved CoParent in Family A
                        int memberId = _db.Database.SqlQuery<int>(
                            "INSERT INTO FamilyMember (Family_ID, Parent_ID, Relation, MemberRole, Status, RequestedAtUtc, DecidedAtUtc, DecidedByParent_ID, " +
                            "                          IsEmergencyContact, EmergencyPriority, EmergencyTimeoutSeconds, CreatedAtUtc, IsDeleted) " +
                            "VALUES (@p0, @p1, 'CoParent', 'CoParent', 'Approved', @p2, @p2, @p3, 0, NULL, 30, @p2, 0); " +
                            "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                            targetFamilyId, joinerParentId, nowUtc, initiatorParentId).Single();

                        // Upsert ChildGuardian rows in ascending Child_ID order
                        foreach (int childId in expectedChildIds.OrderBy(id => id))
                        {
                            // Primary Parent relationship first
                            UpsertChildGuardian(childId, initiatorParentId, "Parent", isPrimary: true, nowUtc: nowUtc);

                            // Co-Parent relationship second
                            UpsertChildGuardian(childId, joinerParentId, "CoParent", isPrimary: false, nowUtc: nowUtc);
                        }

                        // Notify initiator
                        var joiner = _db.Parents.FirstOrDefault(p => p.Parent_ID == joinerParentId);
                        string joinerName = joiner?.FullName ?? "A parent";
                        InsertNotification(initiatorParentId, "Parent",
                            $"{joinerName} accepted your pairing code! Your accounts are now linked as co-parents.",
                            "FamilyPaired");

                        tx.Commit();

                        return new PairingAcceptedResultDto
                        {
                            Linked = true,
                            FamilyId = targetFamilyId,
                            SharedChildIds = expectedChildIds,
                            RetiredSoloFamilyId = retiredSoloFamilyId,
                            Member = GetFamilyMemberById(memberId)
                        };
                    }
                    catch (SqlException ex) when (ex.Number == 1205) // Deadlock victim
                    {
                        tx.Rollback();
                        retryCount++;
                        if (retryCount >= maxRetries) throw;
                        System.Threading.Thread.Sleep(50 * retryCount);
                    }
                }
            }
        }

        private void UpsertChildGuardian(int childId, int parentId, string relation, bool isPrimary, DateTime nowUtc)
        {
            var existing = _db.Database.SqlQuery<ChildGuardianRow>(
                "SELECT ChildGuardian_ID, IsDeleted, Relation, CanApprovePause, IsPrimary " +
                "FROM ChildGuardian WITH (UPDLOCK, HOLDLOCK) " +
                "WHERE Child_ID = @p0 AND Parent_ID = @p1",
                childId, parentId).FirstOrDefault();

            if (existing != null)
            {
                // Un-delete and update relation & primary flag; CanApprovePause is left UNCHANGED per owner decision
                _db.Database.ExecuteSqlCommand(
                    "UPDATE ChildGuardian SET IsDeleted = 0, Relation = @p0, IsPrimary = @p1 WHERE ChildGuardian_ID = @p2",
                    relation, isPrimary, existing.ChildGuardian_ID);
            }
            else
            {
                // Insert brand new row; CanApprovePause = 0 per owner decision
                _db.Database.ExecuteSqlCommand(
                    "INSERT INTO ChildGuardian (Child_ID, Parent_ID, Relation, IsPrimary, CanApprovePause, CreatedAt, IsDeleted) " +
                    "VALUES (@p0, @p1, @p2, @p3, 0, @p4, 0)",
                    childId, parentId, relation, isPrimary, nowUtc);
            }
        }

        // =================================================================
        // PHASE 2 FAMILY LEAVE & REVOCATION OPERATIONS
        // =================================================================

        public LeaveFamilyResultDto LeaveFamily(int callerParentId, bool confirm)
        {
            if (callerParentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(callerParentId));
            if (!confirm)
                throw new ArgumentException("Confirmation is required (confirm: true).", nameof(confirm));

            int familyId = ResolveFamilyId(callerParentId);
            if (familyId <= 0)
                throw new KeyNotFoundException("You do not belong to an active family.");

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                // Level 1 lock: FamilyEscalationLock:{familyId} (Exclusive)
                int rc1 = AcquireLock($"FamilyEscalationLock:{familyId}", "Exclusive");
                if (rc1 < 0) throw new ConflictException("Could not acquire escalation lock. Please retry.");

                // Level 2 lock: ParentMembership:{callerParentId} (Exclusive)
                int rc2 = AcquireLock($"ParentMembership:{callerParentId}", "Exclusive");
                if (rc2 < 0) throw new ConflictException("Could not acquire membership lock. Please retry.");

                // Check active cry escalations
                int activeEscalations = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM CryEscalationState WITH (UPDLOCK, HOLDLOCK) " +
                    "WHERE Family_ID = @p0 AND Status IN ('Escalating', 'UnacknowledgedFallback') AND IsDeleted = 0",
                    familyId).Single();

                if (activeEscalations > 0)
                    throw new ConflictException("Cannot leave family during an active baby cry escalation.");

                var fam = _db.Database.SqlQuery<FamilyAccountRow>(
                    "SELECT Family_ID, PrimaryParent_ID, FamilyName, LinkingCode, CodeCreatedAtUtc, CodeExpiresAtUtc, IsCodeActive, CreatedAtUtc " +
                    "FROM FamilyAccount WITH (UPDLOCK, HOLDLOCK) WHERE Family_ID = @p0 AND IsDeleted = 0",
                    familyId).FirstOrDefault();

                if (fam == null)
                    throw new KeyNotFoundException("Active family not found.");

                var nowUtc = DateTime.UtcNow;
                bool isPrimary = fam.PrimaryParent_ID == callerParentId;

                if (isPrimary)
                {
                    // Primary parent can only leave if solo family (0 other non-deleted members)
                    int otherMembers = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                        "WHERE Family_ID = @p0 AND Parent_ID != @p1 AND IsDeleted = 0",
                        familyId, callerParentId).Single();

                    if (otherMembers > 0)
                        throw new ConflictException("Primary parent cannot leave a family that still has active members. Revoke other members before disbanding.");

                    // Solo family disbanding:
                    // 1. Invalidate all unredeemed pairing codes for this family
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE ParentPairingCode SET IsRevoked = 1 WHERE Family_ID = @p0 AND RedeemedAtUtc IS NULL AND IsRevoked = 0",
                        familyId);

                    // 2. Soft-delete FamilyAccount
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyAccount SET IsDeleted = 1, IsCodeActive = 0 WHERE Family_ID = @p0",
                        familyId);

                    // 3. Soft-delete primary member row
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyMember SET IsDeleted = 1, Status = 'Retired' WHERE Family_ID = @p0 AND Parent_ID = @p1",
                        familyId, callerParentId);

                    tx.Commit();

                    return new LeaveFamilyResultDto
                    {
                        Success = true,
                        Message = "Successfully disbanded solo family.",
                        FamilyId = familyId,
                        Role = "Primary",
                        FamilyDisbanded = true
                    };
                }
                else
                {
                    // Co-Parent or secondary member departure:
                    // 1. Soft-delete caller's FamilyMember row
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyMember SET IsDeleted = 1, Status = 'Revoked', IsEmergencyContact = 0, EmergencyPriority = NULL, DecidedAtUtc = @p0 " +
                        "WHERE Family_ID = @p1 AND Parent_ID = @p2 AND IsDeleted = 0",
                        nowUtc, familyId, callerParentId);

                    // 2. Exact-child revocation: soft-delete ChildGuardian rows for children shared under this family
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE ChildGuardian SET IsDeleted = 1 " +
                        "WHERE Parent_ID = @p0 AND IsPrimary = 0 " +
                        "  AND Child_ID IN (SELECT c.Child_ID FROM Child c INNER JOIN FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID WHERE fa.Family_ID = @p1)",
                        callerParentId, familyId);

                    // 3. Notify primary parent
                    var leaver = _db.Parents.FirstOrDefault(p => p.Parent_ID == callerParentId);
                    string leaverName = leaver?.FullName ?? "A co-parent";
                    InsertNotification(fam.PrimaryParent_ID, "Parent",
                        $"{leaverName} has left the family. Shared child access has been revoked.",
                        "FamilyMemberLeft");

                    tx.Commit();

                    return new LeaveFamilyResultDto
                    {
                        Success = true,
                        Message = "Successfully left the family.",
                        FamilyId = familyId,
                        Role = "CoParent",
                        FamilyDisbanded = false
                    };
                }
            }
        }

        public bool RevokeMember(int familyMemberId, int parentId)
        {
            if (familyMemberId <= 0)
                throw new ArgumentException("FamilyMember ID must be positive.", nameof(familyMemberId));
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            var row = _db.Database.SqlQuery<FamilyMemberWithFamilyRow>(
                @"SELECT fm.FamilyMember_ID, fm.Family_ID, fm.Parent_ID, fm.Relation, fm.Status, 
                         fa.PrimaryParent_ID
                  FROM FamilyMember fm
                  INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID
                  WHERE fm.FamilyMember_ID = @p0 AND fm.IsDeleted = 0",
                familyMemberId).FirstOrDefault();

            if (row == null)
                throw new KeyNotFoundException("Family member not found.");

            if (row.PrimaryParent_ID != parentId)
                throw new UnauthorizedAccessException("Only the primary account owner can revoke family members.");

            if (row.Parent_ID == parentId)
                throw new InvalidOperationException("The primary parent cannot revoke their own account from the family.");

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                // Level 1 lock: FamilyEscalationLock:{familyId}
                AcquireLock($"FamilyEscalationLock:{row.Family_ID}", "Exclusive");

                // Level 2 locks in ascending order
                int pMin = Math.Min(parentId, row.Parent_ID);
                int pMax = Math.Max(parentId, row.Parent_ID);
                AcquireLock($"ParentMembership:{pMin}", "Exclusive");
                if (pMin != pMax) AcquireLock($"ParentMembership:{pMax}", "Exclusive");

                var nowUtc = DateTime.UtcNow;

                _db.Database.ExecuteSqlCommand(
                    "UPDATE FamilyMember SET Status = 'Revoked', IsDeleted = 1, IsEmergencyContact = 0, EmergencyPriority = NULL, " +
                    "DecidedAtUtc = @p0, DecidedByParent_ID = @p1 WHERE FamilyMember_ID = @p2",
                    nowUtc, parentId, familyMemberId);

                // Exact-child revocation
                _db.Database.ExecuteSqlCommand(
                    "UPDATE ChildGuardian SET IsDeleted = 1 " +
                    "WHERE Parent_ID = @p0 AND IsPrimary = 0 " +
                    "  AND Child_ID IN (SELECT c.Child_ID FROM Child c INNER JOIN FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID WHERE fa.Family_ID = @p1)",
                    row.Parent_ID, row.Family_ID);

                InsertNotification(row.Parent_ID, "Parent",
                    "Your family membership access has been revoked by the primary parent.",
                    "FamilyMemberRevoked");

                tx.Commit();
                return true;
            }
        }

        // =================================================================
        // PHASE 3 EMERGENCY GUARDIAN MANAGEMENT

        public int AddEmergencyGuardian(int parentId, int childId, string relation, int? priority, int? timeoutSeconds, int? guardianParentId = null)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));
            if (string.IsNullOrWhiteSpace(relation))
                throw new ArgumentException("Relation must be provided.", nameof(relation));

            int targetGuardianParentId = (guardianParentId.HasValue && guardianParentId.Value > 0)
                ? guardianParentId.Value
                : parentId;

            // Validate timeout: 15-180 seconds; default 30
            int resolvedTimeout = timeoutSeconds ?? 30;
            if (timeoutSeconds.HasValue && (timeoutSeconds.Value < 15 || timeoutSeconds.Value > 180))
                throw new InvalidOperationException("Emergency timeout must be between 15 and 180 seconds.");

            var nowUtc = DateTime.UtcNow;

            // Verify child exists
            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            // Verify caller is the primary parent of the family containing this child
            int familyId = 0;
            if (child.Parent_ID.HasValue)
            {
                familyId = _db.Database.SqlQuery<int>(
                    "SELECT Family_ID FROM FamilyAccount WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                    child.Parent_ID.Value).FirstOrDefault();
            }
            if (familyId <= 0)
            {
                familyId = _db.Database.SqlQuery<int>(
                    "SELECT TOP 1 Family_ID FROM FamilyMember WHERE Parent_ID = @p0 AND Status = 'Approved' AND IsDeleted = 0",
                    parentId).FirstOrDefault();
            }
            if (familyId <= 0)
                throw new UnauthorizedAccessException("Caller is not associated with an active family.");

            // Only the primary parent can manage emergency guardians
            int primaryParentId = _db.Database.SqlQuery<int>(
                "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                familyId).FirstOrDefault();
            if (primaryParentId <= 0 || primaryParentId != parentId)
                throw new UnauthorizedAccessException("Only the primary parent can manage emergency guardians.");

            // Target parent must exist and not be deleted
            var targetParent = _db.Parents.FirstOrDefault(p => p.Parent_ID == targetGuardianParentId && !p.IsDeleted);
            if (targetParent == null)
                throw new KeyNotFoundException("Target guardian parent not found.");

            // Co-parents are not emergency alternatives in the guardian priority chain
            if (targetGuardianParentId != parentId)
            {
                bool isCoParent = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID = @p1 AND MemberRole = 'CoParent' AND IsDeleted = 0",
                    familyId, targetGuardianParentId).Single() > 0;
                if (isCoParent)
                    throw new InvalidOperationException("Co-parents cannot be designated as emergency alternatives.");
            }

            // F-06: Serialize add/configuration with FamilyEmergency transaction lock
            using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                int lockRc = AcquireLock($"FamilyEmergency:{familyId}", "Exclusive");
                if (lockRc < 0)
                    throw new InvalidOperationException("Could not acquire lock for emergency guardian management. Please retry.");

                // F-04: Retire expired pending reservations before evaluating max limits and priority uniqueness
                CleanExpiredPendingInvitations(familyId, nowUtc);

                // Check maximum 3 emergency alternatives limit (Approved or Pending)
                bool alreadyEmergency = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                    "WHERE Family_ID = @p0 AND Parent_ID = @p1 AND IsEmergencyContact = 1 AND Status IN ('Approved', 'Pending') AND IsDeleted = 0",
                    familyId, targetGuardianParentId).Single() > 0;

                int emergencyContactCount = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                    "WHERE Family_ID = @p0 AND IsEmergencyContact = 1 AND Status IN ('Approved', 'Pending') AND IsDeleted = 0",
                    familyId).Single();
                if (!alreadyEmergency && emergencyContactCount >= MaxEmergencyAlternatives)
                    throw new InvalidOperationException("Maximum of 3 emergency alternatives per family already reached.");

                if (priority.HasValue && (priority.Value < 1 || priority.Value > MaxEmergencyAlternatives))
                    throw new InvalidOperationException($"Emergency priority must be between 1 and {MaxEmergencyAlternatives}.");

                // Validate priority uniqueness within the family's emergency contacts (exclude target guardian themselves)
                if (priority.HasValue)
                {
                    int priorityConflictCount = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                        "WHERE Family_ID = @p0 AND IsEmergencyContact = 1 AND Status IN ('Approved', 'Pending') AND IsDeleted = 0 AND EmergencyPriority = @p1 AND Parent_ID <> @p2",
                        familyId, priority.Value, targetGuardianParentId).Single();
                    if (priorityConflictCount > 0)
                        throw new InvalidOperationException($"Priority {priority.Value} is already in use by another emergency contact in this family.");
                }

                // F-06: Store family timeout consistently on primary parent's FamilyMember row
                _db.Database.ExecuteSqlCommand(
                    "UPDATE FamilyMember SET EmergencyTimeoutSeconds = @p0 WHERE Family_ID = @p1 AND Parent_ID = @p2 AND IsDeleted = 0",
                    resolvedTimeout, familyId, primaryParentId);

                int familyMemberId;
                bool isSelfAdd = (targetGuardianParentId == parentId);

                var existingCg = _db.Database.SqlQuery<ChildGuardianRow>(
                    "SELECT ChildGuardian_ID, IsDeleted, CanApprovePause FROM ChildGuardian WITH (UPDLOCK, HOLDLOCK) " +
                    "WHERE Child_ID = @p0 AND Parent_ID = @p1",
                    childId, targetGuardianParentId).FirstOrDefault();
                bool hasActiveChildGuardian = (existingCg != null && !existingCg.IsDeleted);

                if (isSelfAdd || hasActiveChildGuardian)
                {
                    if (isSelfAdd)
                    {
                        UpsertChildGuardian(childId, targetGuardianParentId, relation, isPrimary: false, nowUtc: nowUtc);
                    }

                    familyMemberId = _db.Database.SqlQuery<int>(
                        "SELECT FamilyMember_ID FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                        familyId, targetGuardianParentId).FirstOrDefault();

                    if (familyMemberId > 0)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE FamilyMember SET IsEmergencyContact = 1, EmergencyPriority = @p0 WHERE FamilyMember_ID = @p1",
                            priority ?? 0, familyMemberId);
                    }
                    else
                    {
                        _db.Database.ExecuteSqlCommand(
                            "INSERT INTO FamilyMember (Family_ID, Parent_ID, Relation, MemberRole, Status, RequestedAtUtc, DecidedAtUtc, DecidedByParent_ID, " +
                            "                          IsEmergencyContact, EmergencyPriority, CreatedAtUtc, IsDeleted) " +
                            "VALUES (@p0, @p1, @p2, 'Guardian', 'Approved', @p3, @p4, @p5, 1, @p6, @p7, 0)",
                            familyId, targetGuardianParentId, relation, nowUtc, nowUtc, parentId, priority ?? 0, nowUtc);

                        familyMemberId = _db.Database.SqlQuery<int>(
                            "SELECT FamilyMember_ID FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                            familyId, targetGuardianParentId).FirstOrDefault();
                    }
                }
                else
                {
                    // F-04: Genuine external guardian add.
                    // DO NOT create ChildGuardian yet.
                    // 1. Create a pending GuardianInvitation bound to target guardian
                    string tokenHash = ComputeSha256Hash(Guid.NewGuid().ToString("N"));
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO GuardianInvitation " +
                        "(Child_ID, InvitedByParent_ID, InvitedParent_ID, IdentifierType, IdentifierValue, " +
                        " TokenHash, Status, CreatedAtUtc, ExpiresAtUtc, Relation, IsDeleted) " +
                        "VALUES (@p0, @p1, @p2, 'ParentId', @p3, @p4, 'Pending', @p5, @p6, @p7, 0)",
                        childId, parentId, targetGuardianParentId,
                        targetParent.Username ?? targetParent.EmailAddress ?? targetGuardianParentId.ToString(),
                        tokenHash, nowUtc, nowUtc.AddHours(72), relation);

                    // 2. Insert/update FamilyMember as Status = 'Pending'
                    familyMemberId = _db.Database.SqlQuery<int>(
                        "SELECT FamilyMember_ID FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                        familyId, targetGuardianParentId).FirstOrDefault();

                    if (familyMemberId > 0)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE FamilyMember SET Relation = @p0, Status = 'Pending', IsEmergencyContact = 1, EmergencyPriority = @p1 " +
                            "WHERE FamilyMember_ID = @p2",
                            relation, priority ?? 0, familyMemberId);
                    }
                    else
                    {
                        _db.Database.ExecuteSqlCommand(
                            "INSERT INTO FamilyMember (Family_ID, Parent_ID, Relation, MemberRole, Status, RequestedAtUtc, DecidedAtUtc, DecidedByParent_ID, " +
                            "                          IsEmergencyContact, EmergencyPriority, CreatedAtUtc, IsDeleted) " +
                            "VALUES (@p0, @p1, @p2, 'Guardian', 'Pending', @p3, NULL, NULL, 1, @p4, @p5, 0)",
                            familyId, targetGuardianParentId, relation, nowUtc, priority ?? 0, nowUtc);

                        familyMemberId = _db.Database.SqlQuery<int>(
                            "SELECT FamilyMember_ID FROM FamilyMember WHERE Family_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                            familyId, targetGuardianParentId).FirstOrDefault();
                    }
                }

                tx.Commit();
                return familyMemberId;
            }
        }
public bool RemoveEmergencyGuardian(int parentId, int childId, int guardianParentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            var nowUtc = DateTime.UtcNow;

            // Verify the child exists
            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                return false;

            // Verify caller is the primary parent of the family containing this child
            // (or direct primary owner of the child when no FamilyAccount has been created yet).
            bool isDirectChildOwner = child.Parent_ID.HasValue && child.Parent_ID.Value == parentId;
            int familyId = ResolveFamilyId(parentId);

            if (familyId > 0)
            {
                int primaryParentId = _db.Database.SqlQuery<int>(
                    "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                    familyId).FirstOrDefault();
                if (primaryParentId <= 0 || primaryParentId != parentId)
                    throw new UnauthorizedAccessException("Only the primary parent can remove emergency guardians.");
            }
            else if (!isDirectChildOwner)
            {
                return false; // Caller is neither in an active family nor the child's owner
            }

            // Verify the child belongs to that family (child's PrimaryParent_ID matches or child is in family via Guardian)
            bool childInFamily = false;
            if (isDirectChildOwner)
            {
                childInFamily = true;
            }
            else
            {
                int childGuardianCount = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(*) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                    childId, parentId).Single();
                childInFamily = childGuardianCount > 0;
            }
            if (!childInFamily)
                return false; // Child does not belong to the caller's family

            // Soft-delete the ChildGuardian row for this child and specific guardian
            var childGuardian = _db.Database.SqlQuery<ChildGuardianRow>(
                "SELECT ChildGuardian_ID, IsDeleted FROM ChildGuardian WITH (UPDLOCK, HOLDLOCK) " +
                "WHERE Child_ID = @p0 AND Parent_ID = @p1",
                childId, guardianParentId).FirstOrDefault();

            if (childGuardian == null || childGuardian.IsDeleted == true)
                return false;

            _db.Database.ExecuteSqlCommand(
                "UPDATE ChildGuardian SET IsDeleted = 1, EmergencyPriority = NULL WHERE ChildGuardian_ID = @p0",
                childGuardian.ChildGuardian_ID);

            // Per Option 1: family-level IsEmergencyContact is retained.
            // No need to clear family-level designation - child-specific access is removed via ChildGuardian soft-delete.

            return true;
        }

        public class EmergencyPairingCodeRow
        {
            public int MonitoringPairingCode_ID { get; set; }
            public int Parent_ID { get; set; }
            public int Child_ID { get; set; }
            public string Relation { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
            public int AttemptCount { get; set; }
        }

        private static string NormalizeAndValidateEmergencyRelation(string relation)
        {
            if (string.IsNullOrWhiteSpace(relation))
                throw new ArgumentException("Relationship must be provided.", nameof(relation));

            string trimmed = relation.Trim();
            if (trimmed.Length < 2 || trimmed.Length > 50)
                throw new ArgumentException("Relationship must be between 2 and 50 characters.", nameof(relation));

            if (string.Equals(trimmed, RelationshipOptions.Other, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Please specify the relationship when 'Other' is selected.", nameof(relation));

            if (string.Equals(trimmed, RelationshipOptions.Father, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, RelationshipOptions.Mother, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "CoParent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Co-Parent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "Primary", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "PrimaryParent", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Father and Mother invitations must use the Co-Parent pairing workflow.");
            }

            return trimmed;
        }

        public EmergencyGuardianPairingCodeCreatedDto CreateEmergencyGuardianPairingCode(int parentId, int childId, string relation)
        {
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));
            return CreateEmergencyGuardianPairingCode(parentId, new List<int> { childId }, relation);
        }

        public EmergencyGuardianPairingCodeCreatedDto CreateEmergencyGuardianPairingCode(int parentId, List<int> childIds, string relation)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (childIds == null || childIds.Count == 0)
                throw new ArgumentException("At least one child must be selected.", nameof(childIds));
            if (childIds.Any(id => id <= 0))
                throw new ArgumentException("All child IDs must be positive.", nameof(childIds));
            if (childIds.Distinct().Count() != childIds.Count)
                throw new ArgumentException("Duplicate child IDs are not allowed.", nameof(childIds));

            string normalizedRelation = NormalizeAndValidateEmergencyRelation(relation);

            // Verify caller is NOT a secondary member of another family (only primary parent may invite)
            var secondaryMembership = _db.Database.SqlQuery<int?>(
                "SELECT fm.Family_ID FROM FamilyMember fm " +
                "INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0 " +
                "WHERE fm.Parent_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0 AND fa.PrimaryParent_ID != @p0",
                parentId).FirstOrDefault();

            if (secondaryMembership.HasValue)
                throw new UnauthorizedAccessException("Only the primary family owner may generate emergency guardian pairing codes.");

            var orderedChildIds = childIds.OrderBy(id => id).ToList();

            // Verify caller has primary ownership of EVERY selected child (Child.Parent_ID or ChildGuardian.IsPrimary = 1)
            foreach (int cid in orderedChildIds)
            {
                bool authorized = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM Child c WHERE c.Child_ID = @p0 AND c.IsDeleted = 0 AND " +
                    "(c.Parent_ID = @p1 OR EXISTS (SELECT 1 FROM ChildGuardian g WHERE g.Child_ID = c.Child_ID AND g.Parent_ID = @p1 AND g.IsPrimary = 1 AND g.IsDeleted = 0))",
                    cid, parentId).Single() > 0;

                if (!authorized)
                    throw new UnauthorizedAccessException($"You are not authorized to generate a pairing code for child ID {cid}.");
            }

            string code = GeneratePairingCode(); // generates e.g. "8YQDL-SQB78"
            string normalized = code.Replace("-", "").Trim().ToUpperInvariant();
            string codeHash = ComputeSha256Hash(normalized);
            DateTime nowUtc = DateTime.UtcNow;
            DateTime expiresAtUtc = nowUtc.AddMinutes(5); // 5-minute TTL
            int primaryChildId = orderedChildIds[0]; // backward compatibility column

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                // Revoke any existing active emergency guardian pairing codes for this parent covering any of these children
                string childInClause = string.Join(",", orderedChildIds);
                _db.Database.ExecuteSqlCommand(
                    "UPDATE m SET m.IsRevoked = 1 " +
                    "FROM dbo.MonitoringPairingCode m " +
                    "WHERE m.Parent_ID = @p0 AND m.RedeemedAtUtc IS NULL AND m.IsRevoked = 0 " +
                    "AND (m.Child_ID IN (" + childInClause + ") OR EXISTS (SELECT 1 FROM dbo.MonitoringPairingCodeChild mc WHERE mc.MonitoringPairingCode_ID = m.MonitoringPairingCode_ID AND mc.Child_ID IN (" + childInClause + ")))",
                    parentId);

                // Insert the new pairing code and retrieve its identity
                int pairingCodeId = _db.Database.SqlQuery<int>(
                    "INSERT INTO dbo.MonitoringPairingCode (Parent_ID, Child_ID, CodeHash, Relation, CreatedAtUtc, ExpiresAtUtc) " +
                    "VALUES (@p0, @p1, @p2, @p3, @p4, @p5); " +
                    "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                    parentId, primaryChildId, codeHash, normalizedRelation, nowUtc, expiresAtUtc).Single();

                // Bind every invited child ID in the normalized bridge table
                foreach (int cid in orderedChildIds)
                {
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO dbo.MonitoringPairingCodeChild (MonitoringPairingCode_ID, Child_ID) VALUES (@p0, @p1)",
                        pairingCodeId, cid);
                }

                tx.Commit();
            }

            return new EmergencyGuardianPairingCodeCreatedDto
            {
                Code = code,
                ExpiresAtUtc = expiresAtUtc,
                ChildIds = orderedChildIds
            };
        }

        public EmergencyGuardianPairingAcceptDto AcceptEmergencyGuardianPairingCode(string code, int parentId)
        {
            return AcceptEmergencyGuardianPairingCode(code, parentId, null);
        }

        public EmergencyGuardianPairingAcceptDto AcceptEmergencyGuardianPairingCode(string code, int parentId, List<int> acceptedChildIds)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Pairing code is required.", nameof(code));
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            // The relationship and child list are taken from the stored invitation (the inviting parent chose them).
            // The accepting guardian is never allowed to supply or override them.
            string normalized = code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
            string codeHash = ComputeSha256Hash(normalized);
            DateTime nowUtc = DateTime.UtcNow;

            CheckRateLimitLockout(parentId, nowUtc);

            // Prevent cross-purpose redemption: reject Co-Parent codes on the Emergency Guardian endpoint.
            int isCoParentCode = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM dbo.ParentPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                codeHash, nowUtc).Single();
            if (isCoParentCode > 0)
            {
                throw new InvalidOperationException("This invitation code is for Co-Parent pairing and cannot be redeemed as an Emergency Guardian code.");
            }

            // Captured from the stored pairing code so they remain available after the transaction commits.
            List<int> invitedChildIds;
            string storedRelation = null;

            // Single-use, 5-minute expiry check within a serializable transaction
            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                // Look up the pairing code - must not be revoked, expired, or already redeemed.
                var pairing = _db.Database.SqlQuery<EmergencyPairingCodeRow>(
                    "SELECT MonitoringPairingCode_ID, Parent_ID, Child_ID, Relation, ExpiresAtUtc, AttemptCount FROM dbo.MonitoringPairingCode WITH (UPDLOCK, HOLDLOCK) WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                    codeHash, nowUtc).FirstOrDefault();

                if (pairing == null)
                {
                    tx.Rollback();
                    RecordRateLimitFailure(parentId, nowUtc);
                    return new EmergencyGuardianPairingAcceptDto
                    {
                        Success = false,
                        Message = "The pairing code is invalid or expired.",
                        Relation = null,
                        ChildIds = new List<int>()
                    };
                }

                // Prevent primary parent from inviting/accepting their own code
                if (pairing.Parent_ID == parentId)
                {
                    tx.Rollback();
                    throw new InvalidOperationException("You cannot accept your own pairing code.");
                }

                // Max 5 attempt defence
                if (pairing.AttemptCount >= 5)
                {
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE dbo.MonitoringPairingCode SET IsRevoked = 1 WHERE MonitoringPairingCode_ID = @p0 AND RedeemedAtUtc IS NULL",
                        pairing.MonitoringPairingCode_ID);
                    tx.Commit();
                    return new EmergencyGuardianPairingAcceptDto
                    {
                        Success = false,
                        Message = "The pairing code is invalid or expired.",
                        Relation = null,
                        ChildIds = new List<int>()
                    };
                }

                // Resolve authoritative invited children from MonitoringPairingCodeChild (fallback to pairing.Child_ID for legacy rows)
                invitedChildIds = _db.Database.SqlQuery<int>(
                    "SELECT Child_ID FROM dbo.MonitoringPairingCodeChild WITH (UPDLOCK, HOLDLOCK) WHERE MonitoringPairingCode_ID = @p0 ORDER BY Child_ID ASC",
                    pairing.MonitoringPairingCode_ID).ToList();

                if (invitedChildIds.Count == 0 && pairing.Child_ID > 0)
                {
                    invitedChildIds.Add(pairing.Child_ID);
                }

                if (invitedChildIds.Count == 0)
                {
                    tx.Rollback();
                    throw new InvalidOperationException("This invitation has no valid children.");
                }

                // If client supplied acceptedChildIds, require an exact set match (no tampering/subset/superset)
                if (acceptedChildIds != null && acceptedChildIds.Count > 0)
                {
                    if (acceptedChildIds.Distinct().Count() != acceptedChildIds.Count ||
                        !invitedChildIds.OrderBy(id => id).SequenceEqual(acceptedChildIds.OrderBy(id => id)))
                    {
                        tx.Rollback();
                        throw new InvalidOperationException("Accepted children must match the invited children exactly.");
                    }
                }

                // Ensure accepting user is not already an approved CoParent of the inviter's family
                int alreadyCoParent = _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM FamilyAccount fa " +
                    "INNER JOIN FamilyMember fm ON fm.Family_ID = fa.Family_ID AND fm.Parent_ID = @p1 AND fm.MemberRole = 'CoParent' AND fm.Status = 'Approved' AND fm.IsDeleted = 0 " +
                    "WHERE fa.PrimaryParent_ID = @p0 AND fa.IsDeleted = 0",
                    pairing.Parent_ID, parentId).Single();

                if (alreadyCoParent > 0)
                {
                    tx.Rollback();
                    throw new InvalidOperationException("You already have parent access for this family.");
                }

                // Ensure every invited child still exists and caller is not already PrimaryParent of any of them
                foreach (int cid in invitedChildIds)
                {
                    int childExists = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(1) FROM Child WHERE Child_ID = @p0 AND IsDeleted = 0",
                        cid).Single();
                    if (childExists == 0)
                    {
                        tx.Rollback();
                        throw new InvalidOperationException($"Invited child ID {cid} is no longer available.");
                    }

                    int alreadyPrimary = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(1) FROM Child c WHERE c.Child_ID = @p0 AND c.IsDeleted = 0 AND " +
                        "(c.Parent_ID = @p1 OR EXISTS (SELECT 1 FROM ChildGuardian cg WHERE cg.Child_ID = c.Child_ID AND cg.Parent_ID = @p1 AND cg.IsPrimary = 1 AND cg.IsDeleted = 0))",
                        cid, parentId).Single();
                    if (alreadyPrimary > 0)
                    {
                        tx.Rollback();
                        throw new InvalidOperationException("You already have primary parent access for one of the invited children.");
                    }
                }

                storedRelation = pairing.Relation;

                // Create or restore ChildGuardian rows atomically in ascending Child_ID order.
                // Respects UQ_ChildGuardian_Child_Parent: restores soft-deleted rows instead of inserting duplicates,
                // preserves existing CanApprovePause when restoring, and sets IsPrimary=0, CanApprovePause=0 on new rows.
                foreach (int cid in invitedChildIds)
                {
                    _db.Database.ExecuteSqlCommand(
                        "IF EXISTS (SELECT 1 FROM dbo.ChildGuardian WITH (UPDLOCK, HOLDLOCK) WHERE Child_ID = @p0 AND Parent_ID = @p1)\n" +
                        "BEGIN\n" +
                        "  UPDATE cg SET cg.Relation = @p2, cg.IsPrimary = 0, cg.IsDeleted = 0,\n" +
                        "    cg.EmergencyPriority = CASE WHEN cg.IsDeleted = 1 THEN NULL ELSE cg.EmergencyPriority END\n" +
                        "  FROM dbo.ChildGuardian cg WHERE cg.Child_ID = @p0 AND cg.Parent_ID = @p1;\n" +
                        "END\n" +
                        "ELSE BEGIN\n" +
                        "  INSERT INTO dbo.ChildGuardian (Child_ID, Parent_ID, Relation, IsPrimary, CanApprovePause, EmergencyPriority, EmergencyTimeoutSeconds, CreatedAt, IsDeleted) VALUES (@p0, @p1, @p2, 0, 0, NULL, 30, GETUTCDATE(), 0);\n" +
                        "END",
                        cid, parentId, pairing.Relation);
                }

                // Mark code as redeemed (single-use)
                _db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.MonitoringPairingCode SET RedeemedAtUtc = @p0 WHERE MonitoringPairingCode_ID = @p1 AND RedeemedAtUtc IS NULL AND IsRevoked = 0",
                    nowUtc, pairing.MonitoringPairingCode_ID);

                tx.Commit();
            }

            return new EmergencyGuardianPairingAcceptDto
            {
                Success = true,
                Message = "Emergency guardian accepted successfully.",
                Relation = storedRelation,
                ChildIds = invitedChildIds
            };
        }

        public EmergencyGuardianPairingValidateDto ValidateEmergencyGuardianPairingCode(string code, int callerParentId)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Pairing code is required.", nameof(code));
            if (callerParentId <= 0)
                throw new ArgumentException("Caller ID must be positive.", nameof(callerParentId));

            string normalized = code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
            string codeHash = ComputeSha256Hash(normalized);
            DateTime nowUtc = DateTime.UtcNow;

            CheckRateLimitLockout(callerParentId, nowUtc);

            // Prevent cross-purpose validation: detect if this is actually a Co-Parent code
            int isCoParentCode = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM dbo.ParentPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                codeHash, nowUtc).Single();
            if (isCoParentCode > 0)
            {
                return new EmergencyGuardianPairingValidateDto
                {
                    Valid = false,
                    Message = "This invitation code is for Co-Parent pairing, not Emergency Guardian access."
                };
            }

            // Read-only preview: active, unredeemed, unexpired only. No state is mutated.
            var pairing = _db.Database.SqlQuery<EmergencyPairingCodeRow>(
                "SELECT MonitoringPairingCode_ID, Parent_ID, Child_ID, Relation, ExpiresAtUtc, AttemptCount FROM dbo.MonitoringPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                codeHash, nowUtc).FirstOrDefault();

            if (pairing == null || pairing.AttemptCount >= 5)
            {
                RecordRateLimitFailure(callerParentId, nowUtc);
                return new EmergencyGuardianPairingValidateDto
                {
                    Valid = false,
                    Message = "The pairing code is invalid or expired."
                };
            }

            if (pairing.Parent_ID == callerParentId)
            {
                throw new InvalidOperationException("You cannot accept your own pairing code.");
            }

            var childrenList = _db.Database.SqlQuery<SharedChildPreviewDto>(
                "SELECT c.Child_ID AS ChildId, c.ChildName " +
                "FROM dbo.MonitoringPairingCodeChild mc " +
                "INNER JOIN dbo.Child c ON c.Child_ID = mc.Child_ID AND c.IsDeleted = 0 " +
                "WHERE mc.MonitoringPairingCode_ID = @p0 " +
                "ORDER BY c.Child_ID ASC",
                pairing.MonitoringPairingCode_ID).ToList();

            if (childrenList.Count == 0 && pairing.Child_ID > 0)
            {
                var child = _db.Children.FirstOrDefault(c => c.Child_ID == pairing.Child_ID && !c.IsDeleted);
                if (child != null)
                {
                    childrenList.Add(new SharedChildPreviewDto
                    {
                        ChildId = child.Child_ID,
                        ChildName = child.ChildName ?? "Child"
                    });
                }
            }

            return new EmergencyGuardianPairingValidateDto
            {
                Valid = true,
                ChildId = childrenList.Count > 0 ? childrenList[0].ChildId : pairing.Child_ID,
                ChildName = childrenList.Count > 0 ? childrenList[0].ChildName : "Child",
                Children = childrenList,
                Relation = pairing.Relation,
                ExpiresAtUtc = pairing.ExpiresAtUtc,
                Message = null
            };
        }

        public InvitationResolveResultDto ResolveInvitationType(string code, int callerParentId)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Pairing code is required.", nameof(code));
            if (callerParentId <= 0)
                throw new ArgumentException("Caller ID must be positive.", nameof(callerParentId));

            string normalized = code.Replace("-", "").Replace(" ", "").Trim().ToUpperInvariant();
            string codeHash = ComputeSha256Hash(normalized);
            DateTime nowUtc = DateTime.UtcNow;

            CheckRateLimitLockout(callerParentId, nowUtc);

            int isCoParent = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM dbo.ParentPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1",
                codeHash, nowUtc).Single();
            if (isCoParent > 0)
            {
                return new InvitationResolveResultDto
                {
                    Valid = true,
                    InvitationType = "CoParent"
                };
            }

            int isEmergencyGuardian = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM dbo.MonitoringPairingCode WHERE CodeHash = @p0 AND IsRevoked = 0 AND RedeemedAtUtc IS NULL AND ExpiresAtUtc > @p1 AND AttemptCount < 5",
                codeHash, nowUtc).Single();
            if (isEmergencyGuardian > 0)
            {
                return new InvitationResolveResultDto
                {
                    Valid = true,
                    InvitationType = "EmergencyGuardian"
                };
            }

            RecordRateLimitFailure(callerParentId, nowUtc);
            throw new InvalidOperationException("The pairing code is invalid or expired.");
        }

        public IEnumerable<GuardianChildAccessDto> GetMyGuardianChildAccess(int parentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            return _db.Database.SqlQuery<GuardianChildAccessDto>(
                @"SELECT cg.Child_ID AS ChildId,
                         c.ChildName,
                         cg.Relation,
                         ISNULL(p.FullName, 'Parent') AS PrimaryParentName,
                         cg.CanApprovePause
                  FROM dbo.ChildGuardian cg
                  INNER JOIN dbo.Child c ON c.Child_ID = cg.Child_ID AND c.IsDeleted = 0
                  LEFT JOIN dbo.Parent p ON p.Parent_ID = c.Parent_ID AND p.IsDeleted = 0
                  WHERE cg.Parent_ID = @p0
                    AND cg.IsDeleted = 0
                    AND cg.IsPrimary = 0
                    -- Only genuine Emergency Guardian relationships are exposed as child
                    -- access. Mother / Father / CoParent / primary-parent (owner) rows are
                    -- parent-level records, not Emergency Guardian access.
                    AND cg.Relation NOT IN ('Mother', 'Father', 'CoParent', 'Parent')
                    AND NOT EXISTS (
                        SELECT 1
                        FROM dbo.FamilyMember fm
                        INNER JOIN dbo.FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                        WHERE fm.Parent_ID = @p0
                          AND fm.MemberRole = 'CoParent'
                          AND fm.Status = 'Approved'
                          AND fm.IsDeleted = 0
                          AND fa.PrimaryParent_ID = c.Parent_ID
                    )
                  ORDER BY c.Child_ID ASC",
                parentId).ToList();
        }

        public bool SetGuardianPausePermission(int parentId, int childId, int guardianParentId, bool canApprovePause)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));
            if (guardianParentId <= 0)
                throw new ArgumentException("Guardian Parent ID must be positive.", nameof(guardianParentId));

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                return false;

            // Only the primary parent of this child/family may configure guardian pause permissions
            var secondaryMembership = _db.Database.SqlQuery<int?>(
                "SELECT fm.Family_ID FROM FamilyMember fm " +
                "INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0 " +
                "WHERE fm.Parent_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0 AND fa.PrimaryParent_ID != @p0",
                parentId).FirstOrDefault();

            if (secondaryMembership.HasValue)
                throw new UnauthorizedAccessException("Only the primary parent can configure guardian permissions.");

            bool isPrimaryOwner = (child.Parent_ID.HasValue && child.Parent_ID.Value == parentId) ||
                _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsPrimary = 1 AND IsDeleted = 0",
                    childId, parentId).Single() > 0;

            if (!isPrimaryOwner)
                throw new UnauthorizedAccessException("You are not authorized to configure permissions for this child.");

            int affected = _db.Database.ExecuteSqlCommand(
                "UPDATE dbo.ChildGuardian SET CanApprovePause = @p0 " +
                "WHERE Child_ID = @p1 AND Parent_ID = @p2 AND IsPrimary = 0 AND IsDeleted = 0",
                canApprovePause, childId, guardianParentId);

            return affected > 0;
        }

        private void EnsurePrimaryParentForChildManagement(int parentId, int childId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            var secondaryMembership = _db.Database.SqlQuery<int?>(
                "SELECT fm.Family_ID FROM FamilyMember fm " +
                "INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0 " +
                "WHERE fm.Parent_ID = @p0 AND fm.Status = 'Approved' AND fm.IsDeleted = 0 AND fa.PrimaryParent_ID != @p0",
                parentId).FirstOrDefault();

            if (secondaryMembership.HasValue)
                throw new UnauthorizedAccessException("Only the primary parent can configure emergency guardian escalation.");

            bool isPrimaryOwner = (child.Parent_ID.HasValue && child.Parent_ID.Value == parentId) ||
                _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsPrimary = 1 AND IsDeleted = 0",
                    childId, parentId).Single() > 0;

            if (!isPrimaryOwner)
                throw new UnauthorizedAccessException("You are not authorized to configure emergency guardians for this child.");
        }

        public EmergencyGuardianDto SetChildGuardianEscalation(int parentId, int childId, int guardianParentId, int? priority, int timeoutSeconds)
        {
            if (guardianParentId <= 0)
                throw new ArgumentException("Guardian Parent ID must be positive.", nameof(guardianParentId));
            if (priority.HasValue && priority.Value < 1)
                throw new ArgumentException("Emergency priority must be a positive integer (>= 1) or unassigned.", nameof(priority));
            if (timeoutSeconds < 15 || timeoutSeconds > 180)
                throw new ArgumentException("Response timeout must be between 15 and 180 seconds.", nameof(timeoutSeconds));

            EnsurePrimaryParentForChildManagement(parentId, childId);

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                var targetExists = _db.Database.SqlQuery<int>(
                    @"SELECT COUNT(1)
                      FROM dbo.ChildGuardian cg WITH (UPDLOCK, HOLDLOCK)
                      WHERE cg.Child_ID = @p0
                        AND cg.Parent_ID = @p1
                        AND cg.IsPrimary = 0
                        AND cg.IsDeleted = 0
                        AND cg.Relation NOT IN ('Mother', 'Father', 'CoParent', 'Parent')
                        AND NOT EXISTS (
                            SELECT 1 FROM dbo.FamilyMember fm
                            INNER JOIN dbo.FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                            WHERE fm.Parent_ID = cg.Parent_ID
                              AND fm.MemberRole IN ('Primary', 'CoParent')
                              AND fm.Status = 'Approved'
                              AND fm.IsDeleted = 0
                              AND fa.PrimaryParent_ID = @p2
                        )",
                    childId, guardianParentId, parentId).Single();

                if (targetExists == 0)
                    throw new KeyNotFoundException("Active emergency guardian link not found for this child.");

                if (priority.HasValue)
                {
                    int duplicateCount = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.ChildGuardian WITH (UPDLOCK, HOLDLOCK)
                          WHERE Child_ID = @p0
                            AND Parent_ID <> @p1
                            AND IsPrimary = 0
                            AND IsDeleted = 0
                            AND EmergencyPriority = @p2",
                        childId, guardianParentId, priority.Value).Single();

                    if (duplicateCount > 0)
                        throw new ConflictException($"Priority {priority.Value} is already assigned to another guardian for this child.");
                }

                _db.Database.ExecuteSqlCommand(
                    @"UPDATE dbo.ChildGuardian
                      SET EmergencyPriority = @p0,
                          EmergencyTimeoutSeconds = @p1
                      WHERE Child_ID = @p2
                        AND Parent_ID = @p3
                        AND IsPrimary = 0
                        AND IsDeleted = 0",
                    (object)priority ?? DBNull.Value, timeoutSeconds, childId, guardianParentId);

                tx.Commit();
            }

            return GetEmergencyGuardians(parentId, childId).FirstOrDefault(g => g.ParentId == guardianParentId);
        }

        public IEnumerable<EmergencyGuardianDto> ReorderChildGuardians(int parentId, int childId, List<ChildGuardianPriorityItemDto> items)
        {
            if (items == null || items.Count == 0)
                throw new ArgumentException("At least one guardian item is required.", nameof(items));

            if (items.Any(i => i == null || i.GuardianParentId <= 0))
                throw new ArgumentException("All guardian parent IDs must be positive.", nameof(items));

            if (items.Select(i => i.GuardianParentId).Distinct().Count() != items.Count)
                throw new ArgumentException("Duplicate guardian entries are not allowed.", nameof(items));

            foreach (var item in items)
            {
                if (item.EmergencyPriority.HasValue && item.EmergencyPriority.Value < 1)
                    throw new ArgumentException("Emergency priority must be a positive integer (>= 1) or unassigned.", nameof(items));
                if (item.EmergencyTimeoutSeconds < 15 || item.EmergencyTimeoutSeconds > 180)
                    throw new ArgumentException("Response timeout must be between 15 and 180 seconds.", nameof(items));
            }

            var assignedPriorities = items
                .Where(i => i.EmergencyPriority.HasValue)
                .Select(i => i.EmergencyPriority.Value)
                .ToList();
            if (assignedPriorities.Distinct().Count() != assignedPriorities.Count)
                throw new ConflictException("Duplicate priorities are not allowed for the same child.");

            EnsurePrimaryParentForChildManagement(parentId, childId);

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                foreach (var item in items)
                {
                    int exists = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.ChildGuardian cg WITH (UPDLOCK, HOLDLOCK)
                          WHERE cg.Child_ID = @p0
                            AND cg.Parent_ID = @p1
                            AND cg.IsPrimary = 0
                            AND cg.IsDeleted = 0
                            AND cg.Relation NOT IN ('Mother', 'Father', 'CoParent', 'Parent')",
                        childId, item.GuardianParentId).Single();

                    if (exists == 0)
                        throw new KeyNotFoundException($"Active emergency guardian {item.GuardianParentId} not found for this child.");
                }

                // Clear priorities on this child first to avoid transient filtered unique index collisions during swaps
                _db.Database.ExecuteSqlCommand(
                    @"UPDATE dbo.ChildGuardian
                      SET EmergencyPriority = NULL
                      WHERE Child_ID = @p0 AND IsPrimary = 0 AND IsDeleted = 0",
                    childId);

                foreach (var item in items)
                {
                    _db.Database.ExecuteSqlCommand(
                        @"UPDATE dbo.ChildGuardian
                          SET EmergencyPriority = @p0,
                              EmergencyTimeoutSeconds = @p1
                          WHERE Child_ID = @p2
                            AND Parent_ID = @p3
                            AND IsPrimary = 0
                            AND IsDeleted = 0",
                        (object)item.EmergencyPriority ?? DBNull.Value,
                        item.EmergencyTimeoutSeconds,
                        childId,
                        item.GuardianParentId);
                }

                tx.Commit();
            }

            return GetEmergencyGuardians(parentId, childId);
        }

        public IEnumerable<EmergencyGuardianDto> GetEmergencyGuardians(int parentId, int childId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            // Verify caller is associated with an active family or directly owns this child
            int familyId = ResolveFamilyId(parentId);

            // Verify child belongs to this family or directly to this parent
            bool childInFamily = _db.Database.SqlQuery<int>(
                @"SELECT COUNT(1) FROM Child c
                  WHERE c.Child_ID = @p0 AND c.IsDeleted = 0
                    AND (c.Parent_ID = @p1
                         OR EXISTS (SELECT 1 FROM ChildGuardian cg
                                    WHERE cg.Child_ID = c.Child_ID AND cg.Parent_ID = @p1 AND cg.IsDeleted = 0))",
                childId, parentId).Single() > 0;
            if (!childInFamily)
                return new List<EmergencyGuardianDto>();

            // Return child-specific Emergency Guardians with their per-child priority & individual timeout
            var rows = _db.Database.SqlQuery<EmergencyGuardianRow>(
                @"SELECT cg.ChildGuardian_ID AS FamilyMemberId,
                         cg.Parent_ID AS ParentId,
                         p.FullName,
                         cg.Relation,
                         CASE WHEN cg.IsPrimary = 1 THEN 'Primary' ELSE ISNULL(fm.MemberRole, 'Guardian') END AS MemberRole,
                         cg.IsPrimary,
                         cg.CanApprovePause,
                         cg.EmergencyPriority,
                         cg.EmergencyTimeoutSeconds
                  FROM ChildGuardian cg
                  INNER JOIN Parent p ON p.Parent_ID = cg.Parent_ID AND p.IsDeleted = 0
                  LEFT JOIN FamilyMember fm ON @p0 > 0 AND fm.Family_ID = @p0 AND fm.Parent_ID = cg.Parent_ID AND fm.IsDeleted = 0
                  WHERE cg.Child_ID = @p1 AND cg.IsDeleted = 0
                      AND cg.IsPrimary = 0
                      -- Only genuine Emergency Guardian relationships are listed per child.
                      -- Mother / Father / CoParent / primary-parent (owner) rows are not Emergency Guardians.
                      AND cg.Relation NOT IN ('Mother', 'Father', 'CoParent', 'Parent')
                  ORDER BY cg.IsPrimary DESC,
                           CASE WHEN cg.EmergencyPriority IS NULL THEN 1 ELSE 0 END ASC,
                           cg.EmergencyPriority ASC,
                           cg.ChildGuardian_ID ASC",
                familyId, childId).ToList();

            return rows.Select(r => new EmergencyGuardianDto
            {
                FamilyMemberId = r.FamilyMemberId,
                ParentId = r.ParentId,
                FullName = r.FullName,
                Relation = r.Relation,
                MemberRole = r.MemberRole,
                IsPrimary = r.IsPrimary,
                CanApprovePause = r.CanApprovePause,
                EmergencyPriority = r.EmergencyPriority,
                EmergencyTimeoutSeconds = r.EmergencyTimeoutSeconds
            });
        }

// =================================================================

        // =================================================================
        // =================================================================

        public FamilyAccountDto RegenerateLinkingCode(int parentId)
        {
            throw new NotSupportedException("This family linking endpoint has been deprecated. Please use /api/family/pairing/*.");
        }

        public FamilyMemberDto RequestJoinFamily(string linkingCode, string relation, int parentId)
        {
            throw new NotSupportedException("This family linking endpoint has been deprecated. Please use /api/family/pairing/*.");
        }

        public FamilyMemberDto DecideJoinRequest(int familyMemberId, bool approve, int parentId)
        {
            throw new NotSupportedException("This family linking endpoint has been deprecated. Please use /api/family/pairing/*.");
        }

        // =================================================================
        // GUARDIAN & EMERGENCY CONTACT MANAGEMENT
        // =================================================================

        public IEnumerable<FamilyMemberDto> GetFamilyMembers(int parentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            int familyId = ResolveFamilyId(parentId);
            if (familyId <= 0)
                return new List<FamilyMemberDto>();

            var rows = _db.Database.SqlQuery<FamilyMemberWithUserRow>(
                @"SELECT fm.FamilyMember_ID, fm.Family_ID, fm.Parent_ID, fm.Relation, fm.MemberRole, fm.Status, 
                         fm.RequestedAtUtc, fm.DecidedAtUtc, fm.DecidedByParent_ID, 
                         fm.IsEmergencyContact, fm.EmergencyPriority, fm.EmergencyTimeoutSeconds, fm.CreatedAtUtc,
                         p.FullName, p.Username, p.EmailAddress, p.PhoneNumber,
                         CASE WHEN fa.PrimaryParent_ID = fm.Parent_ID THEN 1 ELSE 0 END AS IsPrimaryParent
                  FROM FamilyMember fm
                  INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID
                  INNER JOIN Parent p ON p.Parent_ID = fm.Parent_ID
                  WHERE fm.Family_ID = @p0 AND fm.IsDeleted = 0 AND p.IsDeleted = 0
                  ORDER BY CASE WHEN fm.MemberRole IN ('Primary', 'CoParent') OR fa.PrimaryParent_ID = fm.Parent_ID THEN 0 ELSE 1 END ASC,
                           CASE WHEN fm.EmergencyPriority IS NOT NULL AND fm.EmergencyPriority >= 1 THEN 0 ELSE 1 END ASC,
                           ISNULL(fm.EmergencyPriority, 999999) ASC,
                           IsPrimaryParent DESC,
                           fm.FamilyMember_ID ASC",
                familyId).ToList();

            return rows.Select(MapMemberWithUser).ToList();
        }

        public IEnumerable<FamilyMemberDto> ReorderParentContacts(int parentId, List<ParentContactPriorityItemDto> items)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (items == null || items.Count == 0)
                throw new ArgumentException("At least one parent contact item is required.", nameof(items));
            if (items.Any(i => i == null || i.FamilyMemberId <= 0))
                throw new ArgumentException("All family member IDs must be positive.", nameof(items));
            if (items.Select(i => i.FamilyMemberId).Distinct().Count() != items.Count)
                throw new ArgumentException("Duplicate parent contact entries are not allowed.", nameof(items));
            if (items.Any(i => i.Priority < 1))
                throw new ArgumentException("Parent contact priority must be a positive integer (>= 1).", nameof(items));
            if (items.Select(i => i.Priority).Distinct().Count() != items.Count)
                throw new ConflictException("Duplicate priorities are not allowed among parent contacts.");
            if (items.Any(i => i.TimeoutSeconds < 15 || i.TimeoutSeconds > 180))
                throw new ArgumentException("Response timeout must be between 15 and 180 seconds.", nameof(items));

            int familyId = ResolveFamilyId(parentId);
            if (familyId <= 0)
                throw new KeyNotFoundException("Family account not found.");

            int primaryParentId = _db.Database.SqlQuery<int>(
                "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                familyId).FirstOrDefault();

            if (primaryParentId <= 0 || primaryParentId != parentId)
                throw new UnauthorizedAccessException("Only the primary parent can configure the parent-tier alert sequence.");

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                AcquireLock($"FamilyEmergency:{familyId}", "Exclusive");

                foreach (var item in items)
                {
                    int validCount = _db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.FamilyMember fm WITH (UPDLOCK, HOLDLOCK)
                          INNER JOIN dbo.FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                          WHERE fm.FamilyMember_ID = @p0
                            AND fm.Family_ID = @p1
                            AND fm.Status = 'Approved'
                            AND fm.IsDeleted = 0
                            AND (fm.MemberRole IN ('Primary', 'CoParent') OR fm.Parent_ID = fa.PrimaryParent_ID)",
                        item.FamilyMemberId, familyId).Single();

                    if (validCount == 0)
                        throw new KeyNotFoundException($"Approved parent contact {item.FamilyMemberId} not found in this family.");
                }

                // Update parent-tier priorities and timeouts without altering MemberRole or FamilyAccount.PrimaryParent_ID
                foreach (var item in items)
                {
                    _db.Database.ExecuteSqlCommand(
                        @"UPDATE dbo.FamilyMember
                          SET EmergencyPriority = @p0,
                              EmergencyTimeoutSeconds = @p1
                          WHERE FamilyMember_ID = @p2
                            AND Family_ID = @p3
                            AND IsDeleted = 0",
                        item.Priority, item.TimeoutSeconds, item.FamilyMemberId, familyId);
                }

                tx.Commit();
            }

            return GetFamilyMembers(parentId);
        }

        public ChildEscalationSequenceDto GetChildEscalationSequence(int callerUserId, int childId)
        {
            if (callerUserId <= 0)
                throw new ArgumentException("User ID must be positive.", nameof(callerUserId));
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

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

            bool isAuthorized = (child.Parent_ID == callerUserId)
                || _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsDeleted = 0",
                    childId, callerUserId).Single() > 0
                || (familyId > 0 && _db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM FamilyAccount WHERE Family_ID = @p0 AND PrimaryParent_ID = @p1 AND IsDeleted = 0",
                    familyId, callerUserId).Single() > 0);

            if (!isAuthorized)
                throw new UnauthorizedAccessException("You are not authorized to view this child's escalation sequence.");

            var parentContacts = ResolveParentContactsForChild(familyId, childId, child.Parent_ID);
            var allGuardians = GetEmergencyGuardiansInternal(familyId, childId);

            var configuredGuardians = allGuardians
                .Where(g => g.EmergencyPriority.HasValue && g.EmergencyPriority.Value >= 1)
                .OrderBy(g => g.EmergencyPriority.Value)
                .ThenBy(g => g.FamilyMemberId)
                .ToList();

            var unassignedGuardians = allGuardians
                .Where(g => !g.EmergencyPriority.HasValue || g.EmergencyPriority.Value < 1)
                .OrderBy(g => g.FamilyMemberId)
                .ToList();

            var mediaId = _db.Database.SqlQuery<int?>(
                "SELECT TOP 1 SoothingMedia_ID FROM ChildSoothingMedia WHERE Child_ID = @p0 AND IsActive = 1 AND IsDeleted = 0",
                childId).FirstOrDefault();
            bool hasSoothingMedia = mediaId.HasValue && mediaId.Value > 0;

            var steps = new List<EscalationSequenceStepDto>();
            int stepNumber = 1;

            foreach (var p in parentContacts)
            {
                steps.Add(new EscalationSequenceStepDto
                {
                    StepNumber = stepNumber++,
                    Tier = "Parent",
                    ParentId = p.ParentId,
                    FullName = p.FullName,
                    Relation = p.Relation,
                    MemberRole = p.MemberRole,
                    IsPrimaryParent = p.IsPrimaryParent,
                    Priority = p.Priority,
                    TimeoutSeconds = p.TimeoutSeconds,
                    CanApprovePause = true,
                    StatusLabel = p.IsPrimaryParent
                        ? $"Primary Parent — Priority {p.Priority}"
                        : $"Co-Parent — Priority {p.Priority}"
                });
            }

            foreach (var g in configuredGuardians)
            {
                steps.Add(new EscalationSequenceStepDto
                {
                    StepNumber = stepNumber++,
                    Tier = "EmergencyGuardian",
                    ParentId = g.ParentId,
                    FullName = g.FullName,
                    Relation = g.Relation,
                    MemberRole = g.MemberRole,
                    IsPrimaryParent = false,
                    Priority = g.EmergencyPriority,
                    TimeoutSeconds = g.EmergencyTimeoutSeconds,
                    CanApprovePause = g.CanApprovePause,
                    StatusLabel = $"Active Emergency Contact — Priority {g.EmergencyPriority}"
                });
            }

            steps.Add(new EscalationSequenceStepDto
            {
                StepNumber = stepNumber,
                Tier = "NurseryFallback",
                ParentId = null,
                FullName = "Nursery Soothing Media",
                Relation = "System",
                MemberRole = "System",
                IsPrimaryParent = false,
                Priority = null,
                TimeoutSeconds = null,
                CanApprovePause = false,
                StatusLabel = hasSoothingMedia ? "Fallback Ready (Media Saved)" : "Fallback (No Media Saved)"
            });

            return new ChildEscalationSequenceDto
            {
                ChildId = childId,
                ChildName = child.ChildName,
                ParentContacts = parentContacts,
                EmergencyGuardians = configuredGuardians,
                UnassignedGuardians = unassignedGuardians,
                NurseryFallback = new NurseryFallbackDto
                {
                    Enabled = true,
                    HasSoothingMedia = hasSoothingMedia,
                    SoothingMediaUrl = hasSoothingMedia ? $"/api/family/children/{childId}/soothing-media/stream" : null
                },
                Steps = steps
            };
        }

        internal List<ParentEscalationContactDto> ResolveParentContactsForChild(int familyId, int childId, int? childOwnerParentId)
        {
            var result = new List<ParentEscalationContactDto>();

            if (familyId > 0)
            {
                var rows = _db.Database.SqlQuery<ParentContactRow>(
                    @"SELECT fm.FamilyMember_ID AS FamilyMemberId,
                             fm.Parent_ID AS ParentId,
                             p.FullName,
                             p.Username,
                             fm.Relation,
                             fm.MemberRole,
                             CAST(CASE WHEN fa.PrimaryParent_ID = fm.Parent_ID THEN 1 ELSE 0 END AS BIT) AS IsPrimaryParent,
                             fm.EmergencyPriority,
                             fm.EmergencyTimeoutSeconds
                      FROM dbo.FamilyMember fm
                      INNER JOIN dbo.FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                      INNER JOIN dbo.Parent p ON p.Parent_ID = fm.Parent_ID AND p.IsDeleted = 0
                      WHERE fm.Family_ID = @p0
                        AND fm.Status = 'Approved'
                        AND fm.IsDeleted = 0
                        AND (fm.MemberRole IN ('Primary', 'CoParent') OR fm.Parent_ID = fa.PrimaryParent_ID)
                        AND (
                            fm.Parent_ID = fa.PrimaryParent_ID
                            OR EXISTS (SELECT 1 FROM dbo.Child c WHERE c.Child_ID = @p1 AND c.Parent_ID = fm.Parent_ID AND c.IsDeleted = 0)
                            OR EXISTS (SELECT 1 FROM dbo.ChildGuardian cg WHERE cg.Child_ID = @p1 AND cg.Parent_ID = fm.Parent_ID AND cg.IsDeleted = 0)
                        )
                      ORDER BY CASE WHEN fm.EmergencyPriority IS NOT NULL AND fm.EmergencyPriority >= 1 THEN 0 ELSE 1 END ASC,
                               ISNULL(fm.EmergencyPriority, 999999) ASC,
                               CASE WHEN fa.PrimaryParent_ID = fm.Parent_ID THEN 0 ELSE 1 END ASC,
                               fm.FamilyMember_ID ASC",
                    familyId, childId).ToList();

                int fallbackSeq = 1;
                foreach (var r in rows)
                {
                    int timeout = (r.EmergencyTimeoutSeconds >= 15 && r.EmergencyTimeoutSeconds <= 180) ? r.EmergencyTimeoutSeconds : 30;
                    int priority = (r.EmergencyPriority.HasValue && r.EmergencyPriority.Value >= 1)
                        ? r.EmergencyPriority.Value
                        : fallbackSeq;
                    fallbackSeq = Math.Max(fallbackSeq + 1, priority + 1);

                    result.Add(new ParentEscalationContactDto
                    {
                        FamilyMemberId = r.FamilyMemberId,
                        ParentId = r.ParentId,
                        FullName = !string.IsNullOrWhiteSpace(r.FullName) ? r.FullName : r.Username,
                        Username = r.Username,
                        Relation = r.Relation,
                        MemberRole = r.IsPrimaryParent ? "Primary" : r.MemberRole,
                        IsPrimaryParent = r.IsPrimaryParent,
                        Priority = priority,
                        TimeoutSeconds = timeout,
                        CanAcknowledge = true
                    });
                }
            }

            if (result.Count == 0 && childOwnerParentId.HasValue && childOwnerParentId.Value > 0)
            {
                var owner = _db.Parents.FirstOrDefault(p => p.Parent_ID == childOwnerParentId.Value && !p.IsDeleted);
                if (owner != null)
                {
                    result.Add(new ParentEscalationContactDto
                    {
                        FamilyMemberId = 0,
                        ParentId = owner.Parent_ID,
                        FullName = !string.IsNullOrWhiteSpace(owner.FullName) ? owner.FullName : owner.Username,
                        Username = owner.Username,
                        Relation = "Primary Parent",
                        MemberRole = "Primary",
                        IsPrimaryParent = true,
                        Priority = 1,
                        TimeoutSeconds = 30,
                        CanAcknowledge = true
                    });
                }
            }

            return result
                .OrderBy(p => p.Priority)
                .ThenByDescending(p => p.IsPrimaryParent)
                .ThenBy(p => p.FamilyMemberId)
                .ToList();
        }

        private List<EmergencyGuardianDto> GetEmergencyGuardiansInternal(int familyId, int childId)
        {
            var rows = _db.Database.SqlQuery<EmergencyGuardianRow>(
                @"SELECT cg.ChildGuardian_ID AS FamilyMemberId,
                         cg.Parent_ID AS ParentId,
                         p.FullName,
                         cg.Relation,
                         CASE WHEN cg.IsPrimary = 1 THEN 'Primary' ELSE ISNULL(fm.MemberRole, 'Guardian') END AS MemberRole,
                         cg.IsPrimary,
                         cg.CanApprovePause,
                         cg.EmergencyPriority,
                         cg.EmergencyTimeoutSeconds
                  FROM ChildGuardian cg
                  INNER JOIN Parent p ON p.Parent_ID = cg.Parent_ID AND p.IsDeleted = 0
                  LEFT JOIN FamilyMember fm ON @p0 > 0 AND fm.Family_ID = @p0 AND fm.Parent_ID = cg.Parent_ID AND fm.IsDeleted = 0
                  WHERE cg.Child_ID = @p1 AND cg.IsDeleted = 0
                      AND cg.IsPrimary = 0
                      AND cg.Relation NOT IN ('Mother', 'Father', 'CoParent', 'Parent')
                  ORDER BY cg.IsPrimary DESC,
                           CASE WHEN cg.EmergencyPriority IS NULL THEN 1 ELSE 0 END ASC,
                           cg.EmergencyPriority ASC,
                           cg.ChildGuardian_ID ASC",
                familyId, childId).ToList();

            return rows.Select(r => new EmergencyGuardianDto
            {
                FamilyMemberId = r.FamilyMemberId,
                ParentId = r.ParentId,
                FullName = r.FullName,
                Relation = r.Relation,
                MemberRole = r.MemberRole,
                IsPrimary = r.IsPrimary,
                CanApprovePause = r.CanApprovePause,
                EmergencyPriority = r.EmergencyPriority,
                EmergencyTimeoutSeconds = r.EmergencyTimeoutSeconds
            }).ToList();
        }

        private class ParentContactRow
        {
            public int FamilyMemberId { get; set; }
            public int ParentId { get; set; }
            public string FullName { get; set; }
            public string Username { get; set; }
            public string Relation { get; set; }
            public string MemberRole { get; set; }
            public bool IsPrimaryParent { get; set; }
            public int? EmergencyPriority { get; set; }
            public int EmergencyTimeoutSeconds { get; set; }
        }

        public FamilyMemberDto SetEmergencyContact(int familyMemberId, bool isEmergency, int? priority, int? timeoutSeconds, int parentId)
        {
            if (familyMemberId <= 0)
                throw new ArgumentException("FamilyMember ID must be positive.", nameof(familyMemberId));
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            var row = _db.Database.SqlQuery<FamilyMemberWithFamilyRow>(
                @"SELECT fm.FamilyMember_ID, fm.Family_ID, fm.Parent_ID, fm.Relation, fm.Status, 
                         fa.PrimaryParent_ID
                  FROM FamilyMember fm
                  INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID
                  WHERE fm.FamilyMember_ID = @p0 AND fm.IsDeleted = 0",
                familyMemberId).FirstOrDefault();

            if (row == null)
                throw new KeyNotFoundException("Family member not found.");

            if (row.PrimaryParent_ID != parentId)
                throw new UnauthorizedAccessException("Only the primary account owner can manage emergency contacts.");

            if (!string.Equals(row.Status, "Approved", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only approved family members can be designated as emergency contacts.");

            if (row.Parent_ID == parentId)
            {
                if (isEmergency)
                    throw new InvalidOperationException("Primary parent is already the primary emergency responder.");

                if (timeoutSeconds.HasValue)
                {
                    if (timeoutSeconds.Value < 15 || timeoutSeconds.Value > 180)
                        throw new InvalidOperationException("Emergency timeout must be between 15 and 180 seconds.");

                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyMember SET EmergencyTimeoutSeconds = @p0 WHERE FamilyMember_ID = @p1",
                        timeoutSeconds.Value, familyMemberId);
                }

                return GetFamilyMemberById(familyMemberId);
            }

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                int lockRc = AcquireLock($"FamilyEmergency:{row.Family_ID}", "Exclusive");
                if (lockRc < 0)
                {
                    throw new InvalidOperationException("Could not acquire lock for emergency contact configuration. Please retry.");
                }

                // F-04: Retire expired pending reservations before evaluating max limits and priority uniqueness
                CleanExpiredPendingInvitations(row.Family_ID, DateTime.UtcNow);

                if (isEmergency)
                {
                    int currentEmergencyCount = _db.Database.SqlQuery<int>(
                        "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                        "WHERE Family_ID = @p0 AND IsEmergencyContact = 1 AND Status IN ('Approved', 'Pending') AND IsDeleted = 0 AND FamilyMember_ID != @p1",
                        row.Family_ID, familyMemberId).Single();

                    if (currentEmergencyCount >= MaxEmergencyAlternatives)
                    {
                        throw new InvalidOperationException($"A family can have at most {MaxEmergencyAlternatives} emergency contacts.");
                    }

                    // Validate priority uniqueness within the family
                    if (priority.HasValue)
                    {
                        if (priority.Value < 1 || priority.Value > MaxEmergencyAlternatives)
                            throw new InvalidOperationException($"Emergency priority must be between 1 and {MaxEmergencyAlternatives}.");

                        int priorityConflictCount = _db.Database.SqlQuery<int>(
                            "SELECT COUNT(*) FROM FamilyMember WITH (UPDLOCK, HOLDLOCK) " +
                            "WHERE Family_ID = @p0 AND IsEmergencyContact = 1 AND Status IN ('Approved', 'Pending') AND IsDeleted = 0 AND EmergencyPriority = @p1 AND FamilyMember_ID != @p2",
                            row.Family_ID, priority.Value, familyMemberId).Single();
                        if (priorityConflictCount > 0)
                            throw new InvalidOperationException($"Priority {priority.Value} is already in use by another emergency contact in this family.");
                    }

                    int assignPriority = priority ?? (currentEmergencyCount + 1);
                    if (assignPriority < 1 || assignPriority > MaxEmergencyAlternatives)
                        assignPriority = currentEmergencyCount + 1;

                    if (timeoutSeconds.HasValue && (timeoutSeconds.Value < 15 || timeoutSeconds.Value > 180))
                        throw new InvalidOperationException("Emergency timeout must be between 15 and 180 seconds.");

                    int timeout = timeoutSeconds ?? 30;

                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyMember SET IsEmergencyContact = 1, EmergencyPriority = @p0 " +
                        "WHERE FamilyMember_ID = @p1",
                        assignPriority, familyMemberId);

                    // F-06: Store family timeout consistently on primary parent's FamilyMember row
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyMember SET EmergencyTimeoutSeconds = @p0 WHERE Family_ID = @p1 AND Parent_ID = @p2 AND IsDeleted = 0",
                        timeout, row.Family_ID, row.PrimaryParent_ID);
                }
                else
                {
                    _db.Database.ExecuteSqlCommand(
                        "UPDATE FamilyMember SET IsEmergencyContact = 0, EmergencyPriority = NULL " +
                        "WHERE FamilyMember_ID = @p0",
                        familyMemberId);
                }

                tx.Commit();
            }

            return GetFamilyMemberById(familyMemberId);
        }

        public IEnumerable<FamilyMemberDto> ReorderEmergencyContacts(List<EmergencyPriorityUpdateDto> updates, int parentId)
        {
            if (updates == null || updates.Count == 0)
                throw new ArgumentException("Updates list must not be empty.", nameof(updates));
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            var distinctPriorities = updates.Select(u => u.Priority).Distinct().ToList();
            if (distinctPriorities.Count != updates.Count)
                throw new InvalidOperationException("Duplicate priorities are not allowed in emergency contact reordering.");
            if (updates.Any(u => u.Priority < 1 || u.Priority > MaxEmergencyAlternatives))
                throw new InvalidOperationException($"Priority must be between 1 and {MaxEmergencyAlternatives}.");

            int familyId = ResolveFamilyId(parentId);
            if (familyId <= 0)
                throw new KeyNotFoundException("Family not found.");

            int primaryParentId = _db.Database.SqlQuery<int>(
                "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                familyId).FirstOrDefault();

            if (primaryParentId != parentId)
                throw new UnauthorizedAccessException("Only the primary account owner can reorder emergency contacts.");

            using (var tx = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                AcquireLock($"FamilyEmergency:{familyId}", "Exclusive");

                foreach (var item in updates)
                {
                    if (item.Priority >= 1 && item.Priority <= MaxEmergencyAlternatives)
                    {
                        _db.Database.ExecuteSqlCommand(
                            "UPDATE FamilyMember SET EmergencyPriority = @p0 " +
                            "WHERE FamilyMember_ID = @p1 AND Family_ID = @p2 AND IsDeleted = 0 AND IsEmergencyContact = 1",
                            item.Priority, item.FamilyMemberId, familyId);
                    }
                }

                tx.Commit();
            }

            return GetFamilyMembers(parentId);
        }

        public IEnumerable<ChildDto> GetFamilyChildren(int parentId)
        {
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));

            int familyId = ResolveFamilyId(parentId);

            // If we have a resolved family account, load children through the family
            if (familyId > 0)
            {
                var primaryParentId = _db.Database.SqlQuery<int>(
                    "SELECT PrimaryParent_ID FROM FamilyAccount WHERE Family_ID = @p0 AND IsDeleted = 0",
                    familyId).FirstOrDefault();

                if (primaryParentId > 0)
                {
                    return _db.Children
                        .Where(c => c.Parent_ID == primaryParentId && !c.IsDeleted)
                        .Select(c => new ChildDto
                        {
                            Child_ID = c.Child_ID,
                            ChildName = c.ChildName,
                            DOB = c.DOB,
                            Gender = c.Gender,
                            PictureAddress = c.PictureAddress,
                            SpecialRequirements = c.SpecialRequirements,
                            GuardianName = c.GuardianName,
                            GuardianRelation = c.GuardianRelation,
                            GuardianContact = c.GuardianContact,
                            Parent_ID = c.Parent_ID
                        }).ToList();
                }
            }

            // No family account exists (first-use case): load children directly owned by this parent
            // Do not create a FamilyAccount simply to load the children.
            // Only return children owned by this specific parent to avoid exposing
            // children belonging to other parents.
            return _db.Children
                .Where(c => c.Parent_ID == parentId && !c.IsDeleted)
                .Select(c => new ChildDto
                {
                    Child_ID = c.Child_ID,
                    ChildName = c.ChildName,
                    DOB = c.DOB,
                    Gender = c.Gender,
                    PictureAddress = c.PictureAddress,
                    SpecialRequirements = c.SpecialRequirements,
                    GuardianName = c.GuardianName,
                    GuardianRelation = c.GuardianRelation,
                    GuardianContact = c.GuardianContact,
                    Parent_ID = c.Parent_ID
                }).ToList();
        }

        // =================================================================
        // PRIVATE HELPERS
        // =================================================================

        private int AcquireLock(string resource, string lockMode, int timeoutMs = 5000)
        {
            return _db.Database.SqlQuery<int>(
                "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = @p1, @LockOwner = 'Transaction', @LockTimeout = @p2; SELECT @rc;",
                new SqlParameter("@p0", resource),
                new SqlParameter("@p1", lockMode),
                new SqlParameter("@p2", timeoutMs)).FirstOrDefault();
        }

        private static string ComputeSha256Hash(string input)
        {
            using (var sha256 = SHA256.Create())
            {
                var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(input.Trim()));
                var sb = new StringBuilder(64);
                foreach (var b in bytes)
                {
                    sb.Append(b.ToString("x2"));
                }
                return sb.ToString();
            }
        }

        private static string GeneratePairingCode()
        {
            const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ"; // 32 unambiguous chars
            using (var rng = new RNGCryptoServiceProvider())
            {
                var bytes = new byte[10];
                rng.GetBytes(bytes);
                var sb = new StringBuilder(11);
                for (int i = 0; i < 10; i++)
                {
                    if (i == 5) sb.Append('-');
                    sb.Append(alphabet[bytes[i] % alphabet.Length]);
                }
                return sb.ToString();
            }
        }

        private void CheckRateLimitLockout(int parentId, DateTime nowUtc)
        {
            var rateLimit = _db.Database.SqlQuery<RateLimitRow>(
                "SELECT Parent_ID, FailedCount, WindowStartUtc, LockedUntilUtc FROM ParentPairingRateLimit WHERE Parent_ID = @p0",
                parentId).FirstOrDefault();

            if (rateLimit != null && rateLimit.LockedUntilUtc.HasValue && rateLimit.LockedUntilUtc.Value > nowUtc)
            {
                throw new RateLimitLockoutException("Too many failed pairing attempts. Please try again later.");
            }
        }

        private void RecordRateLimitFailure(int parentId, DateTime nowUtc)
        {
            try
            {
                var existing = _db.Database.SqlQuery<RateLimitRow>(
                    "SELECT Parent_ID, FailedCount, WindowStartUtc, LockedUntilUtc FROM ParentPairingRateLimit WHERE Parent_ID = @p0",
                    parentId).FirstOrDefault();

                if (existing == null)
                {
                    _db.Database.ExecuteSqlCommand(
                        "INSERT INTO ParentPairingRateLimit (Parent_ID, FailedCount, WindowStartUtc, LockedUntilUtc) " +
                        "VALUES (@p0, 1, @p1, NULL)",
                        parentId, nowUtc);
                }
                else
                {
                    int newCount = existing.FailedCount + 1;
                    DateTime? lockedUntil = null;
                    if (newCount >= 5)
                    {
                        lockedUntil = nowUtc.AddMinutes(15);
                    }

                    _db.Database.ExecuteSqlCommand(
                        "UPDATE ParentPairingRateLimit SET FailedCount = @p0, LockedUntilUtc = @p1 WHERE Parent_ID = @p2",
                        newCount, (object)lockedUntil ?? DBNull.Value, parentId);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("RecordRateLimitFailure failed: {0}", ex.Message);
            }
        }

        private int ResolveFamilyId(int parentId)
        {
            int familyId = _db.Database.SqlQuery<int>(
                "SELECT Family_ID FROM FamilyAccount WHERE PrimaryParent_ID = @p0 AND IsDeleted = 0",
                parentId).FirstOrDefault();

            if (familyId > 0) return familyId;

            familyId = _db.Database.SqlQuery<int>(
                "SELECT Family_ID FROM FamilyMember WHERE Parent_ID = @p0 AND Status = 'Approved' AND IsDeleted = 0",
                parentId).FirstOrDefault();

            return familyId;
        }

        private FamilyMemberDto GetFamilyMemberById(int familyMemberId)
        {
            var row = _db.Database.SqlQuery<FamilyMemberWithUserRow>(
                @"SELECT fm.FamilyMember_ID, fm.Family_ID, fm.Parent_ID, fm.Relation, fm.MemberRole, fm.Status, 
                         fm.RequestedAtUtc, fm.DecidedAtUtc, fm.DecidedByParent_ID, 
                         fm.IsEmergencyContact, fm.EmergencyPriority, fm.EmergencyTimeoutSeconds, fm.CreatedAtUtc,
                         p.FullName, p.Username, p.EmailAddress, p.PhoneNumber,
                         CASE WHEN fa.PrimaryParent_ID = fm.Parent_ID THEN 1 ELSE 0 END AS IsPrimaryParent
                  FROM FamilyMember fm
                  INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID
                  INNER JOIN Parent p ON p.Parent_ID = fm.Parent_ID
                  WHERE fm.FamilyMember_ID = @p0 AND fm.IsDeleted = 0",
                familyMemberId).FirstOrDefault();

            return row != null ? MapMemberWithUser(row) : null;
        }

        private static string GenerateUniqueLinkingCode()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            using (var rng = RandomNumberGenerator.Create())
            {
                var bytes = new byte[8];
                rng.GetBytes(bytes);
                var sb = new StringBuilder("LC-", 11);
                for (int i = 0; i < 8; i++)
                {
                    sb.Append(chars[bytes[i] % chars.Length]);
                }
                return sb.ToString();
            }
        }

        private FamilyAccountDto MapFamilyAccount(FamilyAccountRow row)
        {
            int memberCount = _db.Database.SqlQuery<int>(
                "SELECT COUNT(*) FROM FamilyMember WHERE Family_ID = @p0 AND Status = 'Approved' AND IsDeleted = 0",
                row.Family_ID).FirstOrDefault();

            int emergencyCount = _db.Database.SqlQuery<int>(
                "SELECT COUNT(*) FROM FamilyMember WHERE Family_ID = @p0 AND Status = 'Approved' AND IsEmergencyContact = 1 AND IsDeleted = 0",
                row.Family_ID).FirstOrDefault();

            var parent = _db.Parents.FirstOrDefault(p => p.Parent_ID == row.PrimaryParent_ID);

            return new FamilyAccountDto
            {
                HasFamily = true,
                FamilyId = row.Family_ID,
                PrimaryParentId = row.PrimaryParent_ID,
                PrimaryParentName = parent?.FullName ?? "Primary Parent",
                FamilyName = row.FamilyName,
                LinkingCode = row.LinkingCode,
                CodeCreatedAtUtc = row.CodeCreatedAtUtc,
                CodeExpiresAtUtc = row.CodeExpiresAtUtc,
                IsCodeActive = row.IsCodeActive && row.CodeExpiresAtUtc > DateTime.UtcNow,
                CreatedAtUtc = row.CreatedAtUtc,
                MemberCount = memberCount,
                EmergencyContactCount = emergencyCount
            };
        }

        private static FamilyMemberDto MapMemberWithUser(FamilyMemberWithUserRow r)
        {
            return new FamilyMemberDto
            {
                FamilyMemberId = r.FamilyMember_ID,
                FamilyId = r.Family_ID,
                ParentId = r.Parent_ID,
                FullName = r.FullName,
                Username = r.Username,
                EmailAddress = r.EmailAddress,
                PhoneNumber = r.PhoneNumber,
                Relation = r.Relation,
                MemberRole = r.MemberRole ?? "Guardian",
                Status = r.Status,
                RequestedAtUtc = r.RequestedAtUtc,
                DecidedAtUtc = r.DecidedAtUtc,
                DecidedByParentId = r.DecidedByParent_ID,
                IsEmergencyContact = r.IsEmergencyContact,
                EmergencyPriority = r.EmergencyPriority,
                EmergencyTimeoutSeconds = r.EmergencyTimeoutSeconds,
                IsPrimaryParent = r.IsPrimaryParent == 1,
                CreatedAtUtc = r.CreatedAtUtc
            };
        }

        private void InsertNotification(int userId, string role, string message, string type)
        {
            try
            {
                _db.Database.ExecuteSqlCommand(
                    "INSERT INTO Notification (UserID, UserRole, Message, IsRead, CreatedAt, Type, IsDeleted) " +
                    "VALUES (@p0, @p1, @p2, 0, GETDATE(), @p3, 0)",
                    userId, role, message, type);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Failed to insert notification: {0}", ex.Message);
            }
        }

        public void Dispose()
        {
            if (_ownsContext)
            {
                _db.Dispose();
            }
        }

        private class FamilyAccountRow
        {
            public int Family_ID { get; set; }
            public int PrimaryParent_ID { get; set; }
            public string FamilyName { get; set; }
            public string LinkingCode { get; set; }
            public DateTime CodeCreatedAtUtc { get; set; }
            public DateTime CodeExpiresAtUtc { get; set; }
            public bool IsCodeActive { get; set; }
            public DateTime CreatedAtUtc { get; set; }
        }

        private class FamilyMemberRow
        {
            public int FamilyMember_ID { get; set; }
            public int Family_ID { get; set; }
            public int Parent_ID { get; set; }
            public string Relation { get; set; }
            public string MemberRole { get; set; }
            public string Status { get; set; }
            public DateTime RequestedAtUtc { get; set; }
            public DateTime? DecidedAtUtc { get; set; }
            public int? DecidedByParent_ID { get; set; }
            public bool IsEmergencyContact { get; set; }
            public int? EmergencyPriority { get; set; }
            public int EmergencyTimeoutSeconds { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public bool IsDeleted { get; set; }
        }

        private class FamilyMemberWithFamilyRow
        {
            public int FamilyMember_ID { get; set; }
            public int Family_ID { get; set; }
            public int Parent_ID { get; set; }
            public string Relation { get; set; }
            public string Status { get; set; }
            public int PrimaryParent_ID { get; set; }
        }

        private class FamilyMemberWithUserRow
        {
            public int FamilyMember_ID { get; set; }
            public int Family_ID { get; set; }
            public int Parent_ID { get; set; }
            public string Relation { get; set; }
            public string MemberRole { get; set; }
            public string Status { get; set; }
            public DateTime RequestedAtUtc { get; set; }
            public DateTime? DecidedAtUtc { get; set; }
            public int? DecidedByParent_ID { get; set; }
            public bool IsEmergencyContact { get; set; }
            public int? EmergencyPriority { get; set; }
            public int EmergencyTimeoutSeconds { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public string FullName { get; set; }
            public string Username { get; set; }
            public string EmailAddress { get; set; }
            public string PhoneNumber { get; set; }
            public int IsPrimaryParent { get; set; }
        }

        private class ParentPairingCodeRow
        {
            public int ParentPairingCode_ID { get; set; }
            public int Family_ID { get; set; }
            public int InitiatorParent_ID { get; set; }
            public string CodeHash { get; set; }
            public string SharedChildIds { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
            public DateTime? RedeemedAtUtc { get; set; }
            public bool IsRevoked { get; set; }
            public int AttemptCount { get; set; }
        }

        private class RateLimitRow
        {
            public int Parent_ID { get; set; }
            public int FailedCount { get; set; }
            public DateTime WindowStartUtc { get; set; }
            public DateTime? LockedUntilUtc { get; set; }
        }

        private class ChildGuardianRow
        {
            public int ChildGuardian_ID { get; set; }
            public bool IsDeleted { get; set; }
            public string Relation { get; set; }
            public bool CanApprovePause { get; set; }
            public bool IsPrimary { get; set; }
        }

        public void CleanExpiredPendingInvitations(int familyId, DateTime nowUtc)
        {
            if (familyId <= 0) return;

            // 1. Mark expired invitations for all children belonging to this family
            _db.Database.ExecuteSqlCommand(
                @"UPDATE gi
                  SET gi.Status = 'Expired', gi.DecidedAtUtc = @p0
                  FROM GuardianInvitation gi
                  INNER JOIN Child c ON c.Child_ID = gi.Child_ID
                  INNER JOIN FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID
                  WHERE fa.Family_ID = @p1 AND gi.Status = 'Pending' AND gi.ExpiresAtUtc <= @p0 AND gi.IsDeleted = 0",
                nowUtc, familyId);

            // 2. Retire matching pending FamilyMember rows where no active Pending invitation remains
            _db.Database.ExecuteSqlCommand(
                @"UPDATE fm
                  SET fm.Status = 'Expired', fm.DecidedAtUtc = @p0, fm.IsDeleted = 1
                  FROM FamilyMember fm
                  WHERE fm.Family_ID = @p1 AND fm.Status = 'Pending' AND fm.IsDeleted = 0
                    AND NOT EXISTS (
                        SELECT 1 FROM GuardianInvitation gi
                        INNER JOIN Child c ON c.Child_ID = gi.Child_ID
                        INNER JOIN FamilyAccount fa ON fa.PrimaryParent_ID = c.Parent_ID
                        WHERE fa.Family_ID = @p1 AND gi.InvitedParent_ID = fm.Parent_ID 
                          AND gi.Status = 'Pending' AND gi.ExpiresAtUtc > @p0 AND gi.IsDeleted = 0
                    )",
                nowUtc, familyId);
        }

        private class ChildGuardianPreviewRow
        {
            public int Child_ID { get; set; }
            public string Relation { get; set; }
        }

        private class EmergencyGuardianRow
        {
            public int FamilyMemberId { get; set; }
            public int ParentId { get; set; }
            public string FullName { get; set; }
            public string Relation { get; set; }
            public string MemberRole { get; set; }
            public bool IsPrimary { get; set; }
            public bool CanApprovePause { get; set; }
            public int? EmergencyPriority { get; set; }
            public int EmergencyTimeoutSeconds { get; set; }
        }
    }
}







