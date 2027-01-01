using System;
using System.Collections.Generic;

namespace WebApplication2.DTOs
{
    public class FamilyAccountDto
    {
        public bool HasFamily { get; set; } = true;
        public int FamilyId { get; set; }
        public int PrimaryParentId { get; set; }
        public string PrimaryParentName { get; set; }
        public string FamilyName { get; set; }
        public string LinkingCode { get; set; }
        public DateTime CodeCreatedAtUtc { get; set; }
        public DateTime CodeExpiresAtUtc { get; set; }
        public bool IsCodeActive { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public int MemberCount { get; set; }
        public int EmergencyContactCount { get; set; }
    }

    public class FamilyMemberDto
    {
        public int FamilyMemberId { get; set; }
        public int FamilyId { get; set; }
        public int ParentId { get; set; }
        public string FullName { get; set; }
        public string Username { get; set; }
        public string EmailAddress { get; set; }
        public string PhoneNumber { get; set; }
        public string Relation { get; set; }
        public string MemberRole { get; set; } // Primary, CoParent, Guardian
        public string Status { get; set; } // Pending, Approved, Rejected, Revoked
        public DateTime RequestedAtUtc { get; set; }
        public DateTime? DecidedAtUtc { get; set; }
        public int? DecidedByParentId { get; set; }
        public bool IsEmergencyContact { get; set; }
        public int? EmergencyPriority { get; set; } // 1, 2, 3
        public int EmergencyTimeoutSeconds { get; set; }
        public bool IsPrimaryParent { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class JoinFamilyRequestDto
    {
        public string LinkingCode { get; set; }
        public string Relation { get; set; } // Father, Guardian, Grandmother, Grandfather, Other
    }

    public class DecideJoinRequestDto
    {
        public bool Approve { get; set; }
    }

    public class SetEmergencyContactDto
    {
        public bool IsEmergencyContact { get; set; }
        public int? Priority { get; set; } // 1, 2, 3
        public int? TimeoutSeconds { get; set; } // e.g. 15 to 120
    }

    public class EmergencyPriorityUpdateDto
    {
        public int FamilyMemberId { get; set; }
        public int Priority { get; set; }
    }

    public class EmergencyGuardianDto
    {
        public int FamilyMemberId { get; set; }
        public int ParentId { get; set; }
        public string FullName { get; set; }
        public string Relation { get; set; }
        public string MemberRole { get; set; } // Primary, CoParent, Guardian
        public bool IsPrimary { get; set; }
        public bool CanApprovePause { get; set; }
        public int? EmergencyPriority { get; set; }
        public int EmergencyTimeoutSeconds { get; set; }
    }

    public class AddEmergencyGuardianRequestDto
    {
        public int ChildId { get; set; }
        public string Relation { get; set; }
        public int? Priority { get; set; }
        public int? TimeoutSeconds { get; set; }
        public int? GuardianParentId { get; set; }
    }

    /// <summary>
    /// Standard relationship options for family members and emergency guardians.
    /// These values are reused across the UI and backend for consistency.
    /// </summary>
    public static class RelationshipOptions
    {
        public const string Mother = "Mother";
        public const string Father = "Father";
        public const string Uncle = "Uncle";
        public const string Aunt = "Aunt";
        public const string Grandfather = "Grandfather";
        public const string Grandmother = "Grandmother";
        public const string ElderSibling = "Elder sibling";
        public const string FamilyFriend = "Family friend";
        public const string Other = "Other";
    }

    public class CryEscalationStateDto
    {
        public int EscalationId { get; set; }
        public Guid AlertId { get; set; }
        public int ChildId { get; set; }
        public string ChildName { get; set; }
        public int? JobId { get; set; }
        public int FamilyId { get; set; }
        public int CurrentStage { get; set; } // 1: Mother, 2: Alt 1, 3: Alt 2, 4: Alt 3, 5: Nobody (Fallback)
        public int? CurrentContactUserId { get; set; }
        public string CurrentContactName { get; set; }
        public string CurrentContactRelation { get; set; }
        public DateTime StageStartedAtUtc { get; set; }
        public DateTime StageDueAtUtc { get; set; }
        public int? AcknowledgedByUserId { get; set; }
        public string AcknowledgedByName { get; set; }
        public DateTime? AcknowledgedAtUtc { get; set; }
        public bool IsFallbackActive { get; set; }
        public DateTime? FallbackActivatedAtUtc { get; set; }
        public string Status { get; set; } // Escalating, Acknowledged, UnacknowledgedFallback, Resolved, Cancelled
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
        public bool CanCurrentCallerAcknowledge { get; set; }
        public bool HasSoothingMedia { get; set; }
        public string SoothingMediaUrl { get; set; }

        // Workstream B (Phase 3): Explicit video-call prompt semantics (never fakes connected state)
        public string CallPromptStatus { get; set; }
        public bool IsVideoCallConnected { get; set; }
    }

    public class CryEscalationHistoryDto
    {
        public int HistoryId { get; set; }
        public int EscalationId { get; set; }
        public Guid AlertId { get; set; }
        public int Stage { get; set; }
        public int TargetUserId { get; set; }
        public string TargetUserName { get; set; }
        public string TargetUserRelation { get; set; }
        public DateTime NotificationSentAtUtc { get; set; }
        public string ActionTaken { get; set; }
        public DateTime? ActionAtUtc { get; set; }
    }

    public class TriggerCryEscalationRequestDto
    {
        public int ChildId { get; set; }
        public int? JobId { get; set; }
        public Guid? AlertId { get; set; }
    }

    public class AcknowledgeCryEscalationRequestDto
    {
        public Guid AlertId { get; set; }
    }

    public class FamilySweepResultDto
    {
        public int ProcessedCount { get; set; }
        public int AdvancedCount { get; set; }
        public int FallbackCount { get; set; }
        public DateTime ServerTimeUtc { get; set; }
        public bool Success { get; set; }
        public string Message { get; set; }
    }

    public class SoothingMediaDto
    {
        public int SoothingMediaId { get; set; }
        public int ChildId { get; set; }
        public string ChildName { get; set; }
        public int ParentId { get; set; }
        public string FileName { get; set; }
        public string ContentType { get; set; }
        public long FileSize { get; set; }
        public int? DurationSeconds { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
        public string StreamUrl { get; set; }
    }

    // =================================================================
    // PHASE 2 PARENT PAIRING DTOs
    // =================================================================

    public class CreatePairingCodeRequestDto
    {
        public List<int> SharedChildIds { get; set; }
        public string Relation { get; set; }
    }

    public class PairingCodeCreatedDto
    {
        public string Code { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public List<int> SharedChildIds { get; set; }
    }

    public class ValidatePairingCodeRequestDto
    {
        public string Code { get; set; }
    }

    public class SharedChildPreviewDto
    {
        public int ChildId { get; set; }
        public string ChildName { get; set; }
    }

    public class ExistingGuardianUpgradePreviewDto
    {
        public int ChildId { get; set; }
        public string CurrentRelation { get; set; }
        public string WillUpgradeTo { get; set; }
    }

    public class PairingCodePreviewDto
    {
        public bool Valid { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public string InitiatorName { get; set; }
        public List<SharedChildPreviewDto> SharedChildren { get; set; }
        public List<ExistingGuardianUpgradePreviewDto> ExistingGuardianUpgrades { get; set; }
        public bool RequiresSoloFamilyRetirement { get; set; }
        public int? SoloFamilyId { get; set; }
    }

    public class AcceptPairingCodeRequestDto
    {
        public string Code { get; set; }
        public List<int> AcceptedChildIds { get; set; }
        public bool Confirm { get; set; }
        public bool ConfirmUpgradeExistingGuardians { get; set; }
    }

    public class PairingAcceptedResultDto
    {
        public bool Linked { get; set; }
        public int FamilyId { get; set; }
        public List<int> SharedChildIds { get; set; }
        public int? RetiredSoloFamilyId { get; set; }
        public FamilyMemberDto Member { get; set; }
    }

    public class LeaveFamilyRequestDto
    {
        public bool Confirm { get; set; }
    }

    public class LeaveFamilyResultDto
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public int FamilyId { get; set; }
        public string Role { get; set; }
        public bool FamilyDisbanded { get; set; }
    }

    /// <summary>
    /// Request DTO for generating an emergency guardian pairing code.
    /// Supports one or multiple children via ChildIds (or single ChildId for backward compatibility).
    /// </summary>
    public class EmergencyGuardianPairingCodeRequestDto
    {
        /// <summary>
        /// Single child ID (backward-compatible). Used when ChildIds is not supplied.
        /// </summary>
        public int ChildId { get; set; }

        /// <summary>
        /// Collection of child IDs to associate the emergency guardian with.
        /// </summary>
        public List<int> ChildIds { get; set; }

        /// <summary>
        /// The relationship of the emergency guardian (Grandmother, Grandfather, Aunt, Uncle, Elder sibling, Family friend, or custom).
        /// </summary>
        public string Relation { get; set; }
    }

    /// <summary>
    /// Response DTO for an emergency guardian pairing code.
    /// </summary>
    public class EmergencyGuardianPairingCodeCreatedDto
    {
        /// <summary>
        /// The one-time pairing code (10 characters).
        /// </summary>
        public string Code { get; set; }

        /// <summary>
        /// The UTC datetime when the code expires.
        /// </summary>
        public DateTime ExpiresAtUtc { get; set; }

        /// <summary>
        /// The authoritative list of child IDs bound to this invitation.
        /// </summary>
        public List<int> ChildIds { get; set; }
    }

    /// <summary>
    /// Request DTO for accepting an emergency guardian pairing code.
    /// </summary>
    public class EmergencyGuardianPairingAcceptRequestDto
    {
        /// <summary>
        /// The pairing code to accept.
        /// </summary>
        public string Code { get; set; }

        /// <summary>
        /// Confirm that the guardian accepts the invitation.
        /// </summary>
        public bool Confirm { get; set; }

        /// <summary>
        /// Optional list of child IDs confirmed by the client; if provided, must match the server's invited list exactly.
        /// </summary>
        public List<int> AcceptedChildIds { get; set; }
    }

    /// <summary>
    /// Response DTO for accepting an emergency guardian pairing code.
    /// </summary>
    public class EmergencyGuardianPairingAcceptDto
    {
        /// <summary>
        /// Indicates whether the acceptance was successful.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Error message if acceptance failed.
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// The ChildGuardian relationship that was established.
        /// </summary>
        public string Relation { get; set; }

        /// <summary>
        /// The child IDs for which ChildGuardian access was established.
        /// </summary>
        public List<int> ChildIds { get; set; }
    }

    /// <summary>
    /// Request DTO for validating (previewing) an emergency guardian pairing code
    /// before accepting it. Read-only: does not redeem or mutate state.
    /// </summary>
    public class EmergencyGuardianPairingValidateRequestDto
    {
        /// <summary>
        /// The pairing code to validate.
        /// </summary>
        public string Code { get; set; }
    }

    /// <summary>
    /// Response DTO for validating an emergency guardian pairing code.
    /// Contains only the information the guardian needs to confirm before accepting.
    /// </summary>
    public class EmergencyGuardianPairingValidateDto
    {
        /// <summary>
        /// Whether the code is currently valid (active, unexpired, unredeemed).
        /// </summary>
        public bool Valid { get; set; }

        /// <summary>
        /// The first child ID the code is scoped to (backward-compatible).
        /// </summary>
        public int ChildId { get; set; }

        /// <summary>
        /// The first child's name (backward-compatible).
        /// </summary>
        public string ChildName { get; set; }

        /// <summary>
        /// All children covered by this emergency guardian invitation.
        /// </summary>
        public List<SharedChildPreviewDto> Children { get; set; }

        /// <summary>
        /// The relationship the inviting parent selected (authoritative).
        /// </summary>
        public string Relation { get; set; }

        /// <summary>
        /// The UTC datetime when the code expires.
        /// </summary>
        public DateTime ExpiresAtUtc { get; set; }

        /// <summary>
        /// Error message when the code is invalid.
        /// </summary>
        public string Message { get; set; }
    }

    public class InvitationResolveResultDto
    {
        public bool Valid { get; set; }
        public string InvitationType { get; set; } // "CoParent" | "EmergencyGuardian"
    }

    public class GuardianChildAccessDto
    {
        public int ChildId { get; set; }
        public string ChildName { get; set; }
        public string Relation { get; set; }
        public string PrimaryParentName { get; set; }
        public bool CanApprovePause { get; set; }
    }

    public class SetGuardianPausePermissionDto
    {
        public int ChildId { get; set; }
        public bool CanApprovePause { get; set; }
    }

    public class SetChildGuardianEscalationDto
    {
        public int ChildId { get; set; }
        public int? EmergencyPriority { get; set; } // Positive integer (>= 1) or null (Unassigned)
        public int EmergencyTimeoutSeconds { get; set; } // 15..180
    }

    public class ChildGuardianPriorityItemDto
    {
        public int GuardianParentId { get; set; }
        public int? EmergencyPriority { get; set; } // Positive integer (>= 1) or null (Unassigned)
        public int EmergencyTimeoutSeconds { get; set; } // 15..180
    }

    public class ReorderChildGuardiansRequestDto
    {
        public List<ChildGuardianPriorityItemDto> Items { get; set; }
    }

    public class ParentContactPriorityItemDto
    {
        public int FamilyMemberId { get; set; }
        public int Priority { get; set; } // Positive integer (>= 1)
        public int TimeoutSeconds { get; set; } // 15..180
    }

    public class ReorderParentContactsRequestDto
    {
        public List<ParentContactPriorityItemDto> Items { get; set; }
    }

    public class ParentEscalationContactDto
    {
        public int FamilyMemberId { get; set; }
        public int ParentId { get; set; }
        public string FullName { get; set; }
        public string Username { get; set; }
        public string Relation { get; set; }
        public string MemberRole { get; set; }
        public bool IsPrimaryParent { get; set; }
        public int Priority { get; set; }
        public int TimeoutSeconds { get; set; }
        public bool CanAcknowledge { get; set; }
    }

    public class NurseryFallbackDto
    {
        public bool Enabled { get; set; }
        public bool HasSoothingMedia { get; set; }
        public string SoothingMediaUrl { get; set; }

        // Workstream B (Phase 3): Explicit video-call prompt semantics (never fakes connected state)
        public string CallPromptStatus { get; set; }
        public bool IsVideoCallConnected { get; set; }
    }

    public class EscalationSequenceStepDto
    {
        public int StepNumber { get; set; }
        public string Tier { get; set; } // "Parent" | "EmergencyGuardian" | "NurseryFallback"
        public int? ParentId { get; set; }
        public string FullName { get; set; }
        public string Relation { get; set; }
        public string MemberRole { get; set; }
        public bool IsPrimaryParent { get; set; }
        public int? Priority { get; set; }
        public int? TimeoutSeconds { get; set; }
        public bool CanApprovePause { get; set; }
        public string StatusLabel { get; set; }
    }

    public class ChildEscalationSequenceDto
    {
        public int ChildId { get; set; }
        public string ChildName { get; set; }
        public List<ParentEscalationContactDto> ParentContacts { get; set; }
        public List<EmergencyGuardianDto> EmergencyGuardians { get; set; }
        public List<EmergencyGuardianDto> UnassignedGuardians { get; set; }
        public NurseryFallbackDto NurseryFallback { get; set; }
        public List<EscalationSequenceStepDto> Steps { get; set; }
    }
}
