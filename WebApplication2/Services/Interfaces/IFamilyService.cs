using System;
using System.Collections.Generic;
using WebApplication2.DTOs;

namespace WebApplication2.Services.Interfaces
{
    public interface IFamilyService
    {
        FamilyAccountDto GetFamilyAccount(int parentId);
        PairingCodeCreatedDto CreatePairingCode(int initiatorParentId, List<int> sharedChildIds);
        PairingCodePreviewDto ValidatePairingCode(string code, int callerParentId);
        PairingAcceptedResultDto AcceptPairingCode(string code, List<int> acceptedChildIds, bool confirm, bool confirmUpgradeExistingGuardians, int joinerParentId);
        LeaveFamilyResultDto LeaveFamily(int callerParentId, bool confirm);
        FamilyAccountDto GetOrCreateFamily(int parentId);
        FamilyAccountDto RegenerateLinkingCode(int parentId);
        FamilyMemberDto RequestJoinFamily(string linkingCode, string relation, int parentId);
        IEnumerable<FamilyMemberDto> GetFamilyMembers(int parentId);
        FamilyMemberDto DecideJoinRequest(int familyMemberId, bool approve, int parentId);
        bool RevokeMember(int familyMemberId, int parentId);
        FamilyMemberDto SetEmergencyContact(int familyMemberId, bool isEmergency, int? priority, int? timeoutSeconds, int parentId);
        IEnumerable<FamilyMemberDto> ReorderEmergencyContacts(List<EmergencyPriorityUpdateDto> updates, int parentId);
        IEnumerable<ChildDto> GetFamilyChildren(int parentId);
        int AddEmergencyGuardian(int parentId, int childId, string relation, int? priority, int? timeoutSeconds, int? guardianParentId = null);
        bool RemoveEmergencyGuardian(int parentId, int childId, int guardianParentId);
        IEnumerable<EmergencyGuardianDto> GetEmergencyGuardians(int parentId, int childId);

        EmergencyGuardianPairingCodeCreatedDto CreateEmergencyGuardianPairingCode(int parentId, int childId, string relation);
        EmergencyGuardianPairingCodeCreatedDto CreateEmergencyGuardianPairingCode(int parentId, List<int> childIds, string relation);
        EmergencyGuardianPairingAcceptDto AcceptEmergencyGuardianPairingCode(string code, int parentId);
        EmergencyGuardianPairingAcceptDto AcceptEmergencyGuardianPairingCode(string code, int parentId, List<int> acceptedChildIds);

        /// <summary>
        /// Read-only preview of an emergency guardian pairing code before acceptance.
        /// Does not redeem or mutate any state.
        /// </summary>
        EmergencyGuardianPairingValidateDto ValidateEmergencyGuardianPairingCode(string code, int callerParentId);

        /// <summary>
        /// Safely resolves the invitation type ("CoParent" or "EmergencyGuardian") for a code
        /// without mutating state or leaking family/child details.
        /// </summary>
        InvitationResolveResultDto ResolveInvitationType(string code, int callerParentId);

        /// <summary>
        /// Returns the children for which the authenticated user has been granted
        /// child-scoped Emergency Guardian access (IsPrimary = 0, IsDeleted = 0).
        /// </summary>
        IEnumerable<GuardianChildAccessDto> GetMyGuardianChildAccess(int parentId);

        /// <summary>
        /// Updates ChildGuardian.CanApprovePause for a specific child and guardian (Primary Parent only).
        /// </summary>
        bool SetGuardianPausePermission(int parentId, int childId, int guardianParentId, bool canApprovePause);

        /// <summary>
        /// Configures a child-specific Emergency Guardian's priority (>= 1 or null) and individual timeout (15-180s).
        /// </summary>
        EmergencyGuardianDto SetChildGuardianEscalation(int parentId, int childId, int guardianParentId, int? priority, int timeoutSeconds);

        /// <summary>
        /// Atomically reorders child-specific Emergency Guardian priorities and timeouts for a child.
        /// </summary>
        IEnumerable<EmergencyGuardianDto> ReorderChildGuardians(int parentId, int childId, List<ChildGuardianPriorityItemDto> items);

        /// <summary>
        /// Atomically reorders parent-tier contacts (Primary Parent and Co-Parents) and their timeouts (Primary Parent only).
        /// </summary>
        IEnumerable<FamilyMemberDto> ReorderParentContacts(int parentId, List<ParentContactPriorityItemDto> items);

        /// <summary>
        /// Returns the authoritative, backend-resolved ordered cry-escalation sequence for a child.
        /// </summary>
        ChildEscalationSequenceDto GetChildEscalationSequence(int callerUserId, int childId);
    }
}
