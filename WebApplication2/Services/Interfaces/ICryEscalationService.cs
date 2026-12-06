using System;
using System.Collections.Generic;
using WebApplication2.DTOs;

namespace WebApplication2.Services.Interfaces
{
    public interface ICryEscalationService
    {
        CryEscalationStateDto TriggerCryEscalation(int childId, int? jobId, Guid alertId, int callerUserId);
        CryEscalationStateDto TriggerTestCryEscalation(int childId, int callerUserId);
        CryEscalationStateDto AdvanceTestEscalation(Guid alertId, int callerUserId);
        CryEscalationStateDto AcknowledgeEscalation(Guid alertId, int callerUserId);
        FamilySweepResultDto ProcessDueFamilyEscalations();
        CryEscalationStateDto GetEscalationStatus(Guid alertId, int callerUserId);
        CryEscalationStateDto GetActiveEscalationForChild(int childId, int callerUserId);
        IEnumerable<CryEscalationHistoryDto> GetEscalationHistory(Guid alertId, int callerUserId);

        /// <summary>
        /// Atomically attempts to acquire the fallback playback claim for an escalation on behalf of a
        /// monitoring device session. Only one active claim (Claimed or Playing) can exist per escalation
        /// at a time, enforced by the database unique filtered index on CryFallbackPlaybackClaim.
        /// </summary>
        /// <param name="escalationId">The CryEscalationState.Escalation_ID to claim.</param>
        /// <param name="deviceSessionId">The MonitoringDeviceSession_ID of the requesting device.</param>
        /// <param name="leaseSeconds">Lease duration in seconds (default 60).</param>
        /// <returns>Claim result. Success=true means the device now holds the active claim.</returns>
        FallbackClaimResult TryClaimFallbackPlayback(int escalationId, int deviceSessionId, int leaseSeconds = 60);

        /// <summary>
        /// Validates that an active, unexpired fallback playback claim exists for the given alert, that it
        /// belongs to the requesting device session, that the escalation is still UnacknowledgedFallback with
        /// IsFallbackActive = 1, and that the device session is still valid.
        /// </summary>
        /// <param name="alertId">The CryAlert identifier.</param>
        /// <param name="childId">The child paired to the device.</param>
        /// <param name="deviceSessionId">The MonitoringDeviceSession_ID of the requesting device.</param>
        /// <param name="escalationId">The matched escalation ID when valid.</param>
        /// <returns>True when the claim is valid and playback may proceed.</returns>
        bool ValidateFallbackPlaybackClaim(Guid alertId, int childId, int deviceSessionId, out int escalationId);
    }
}
