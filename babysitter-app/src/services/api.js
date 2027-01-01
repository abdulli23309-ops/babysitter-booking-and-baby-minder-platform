import apiClient, { apiGet, apiPost, apiPut, apiDelete } from './apiClient';

export const API = {
  // Get matching sitters for a job
  getMatchingSitters: (jobId) => apiGet(`/matching/matches/${jobId}`),

  // Get job details
  getJobDetails: (jobId) => apiGet(`/jobs/jobdetails/${jobId}`),

  // Phase 8D: every day of a series, for the "Day X of N" pagination bar.
  // Used by BOTH the parent BookingStatus and the sitter CompletedJobDetails so
  // they see identical siblings — /jobs/sitter/{id} only returns days ASSIGNED
  // to that sitter, which hid cancelled / released siblings from them.
  getSeriesJobs: (seriesId) => apiGet(`/jobs/series/${seriesId}`),

  // Get all sitters (search sitters)
  getSitters: () => apiPost('/matching/search-sitters', {}),

  // Search sitters with a filter payload (auth-capable; replaces raw fetch)
  searchSitters: (payload) => apiPost('/matching/search-sitters', payload),

  // Parent invite-hire flow
  inviteSitters: (jobId, payload) => apiPost(`/jobs/${jobId}/invite`, payload),
  getJobInvitations: (jobId) => apiGet(`/jobs/${jobId}/invitations`),
  hireSitter: (jobId, payload) => apiPost(`/jobs/${jobId}/hire`, payload),

  // Sitter invitations flow
  getSitterInvitations: () => apiGet('/sitter/invitations'),
  acceptInvitation: (invitationId) => apiPost(`/sitter/invitations/${invitationId}/accept`, {}),
  acceptSelectedInvitations: (invitationIds) => apiPost('/sitter/invitations/accept-selected', { InvitationIds: invitationIds }),
  declineInvitation: (invitationId) => apiPost(`/sitter/invitations/${invitationId}/decline`, {}),
  declineInvitationByJob: (jobId) => apiPost(`/sitter/invitations/decline-by-job/${jobId}`, {}),

  // Sitter earnings
  getSitterEarnings: (sitterId) => apiGet(`/babysitter/earnings/${sitterId}`),

  // Get sitter availability
  getSitterAvailability: (sitterId) => apiGet(`/matching/availability/${sitterId}`),

  // Get open jobs (optionally filtered by city)
  getJobs: (city) => {
    const url = city
      ? `/jobs?city=${encodeURIComponent(city)}`
      : '/jobs';
    return apiGet(url);
  },

  // Confirm a job (sitter accepts)
  confirmJob: (jobId, sitterId) => apiPost(`/jobs/confirm/${jobId}/${sitterId}`, {}),

  // Confirm bulk jobs
  confirmJobsBulk: (jobIds, sitterId) => apiPost('/jobs/confirm-bulk', { JobIds: jobIds, SitterId: sitterId }),

  // Update job status (start session / cancel / complete) — replaces raw fetch
  updateJobStatus: (jobId, status) => apiPost(`/jobs/updateStatus/${jobId}`, { Status: status }),

  // Phase 8D: sitter releases a single assigned day of a series back to Open.
  declineDay: (jobId) => apiPost(`/jobs/decline-day/${jobId}`, {}),

  // Cancel selected pending (Open) occurrences of a series
  cancelSelectedJobs: (jobIds, reason) => apiPost('/jobs/cancel-selected', { JobIds: jobIds, Reason: reason }),

  // Clear all availability for a sitter
  clearAllAvailability: (sitterId) => apiDelete(`/matching/availability/clear/${sitterId}`),

  // Get job requests specifically matched to a sitter's availability
  getJobRequests: (sitterId) => apiGet(`/matching/jobrequests?sitterId=${sitterId}`),

  // Get reviews for a user (parent or sitter)
  getUserReviews: (userId, role) => apiGet(`/review/user/${userId}/${role}`),

  // Phase 6.1 mutual reviews: both reviews (Parent->Sitter and Sitter->Parent)
  // attached to one job.
  getReviewsForJob: (jobId) => apiGet(`/review/job/${jobId}`),

  // Save sitter availability
  saveAvailability: (payload) => {
    const body = {
      SitterId: payload.SitterId ?? payload.sitterId ?? payload.BabySitter_ID,
      Date: payload.Date ?? payload.date,
      SlotIds: payload.SlotIds ?? payload.slotIds,
      City: payload.City ?? payload.city,
    };
    // Forward lat/lng/radius if provided (ignored by current backend, but ready for future schema)
    if (payload.Latitude !== undefined) body.Latitude = payload.Latitude;
    if (payload.Longitude !== undefined) body.Longitude = payload.Longitude;
    if (payload.RadiusKm !== undefined) body.RadiusKm = payload.RadiusKm;
    if (payload.HourlyRate !== undefined) body.HourlyRate = payload.HourlyRate;
    return apiPost('/matching/availability/save', body);
  },

  // ---- Recurring weekly availability rules (sitter) ----
  // All routes require [SessionAuthorize(Roles = "Sitter")]. The feature flag
  // EnableRecurringRules must be "true" on the backend for these to work;
  // when off, every call returns 400 "Recurring availability rules are currently disabled."
  createRecurringRule: (dto) => apiPost('/api/recurring-rules/create', dto),
  getRecurringRules: () => apiGet('/api/recurring-rules'),
  updateRecurringRule: (ruleId, dto) => apiPut(`/api/recurring-rules/${ruleId}`, dto),
  setRecurringRuleActive: (ruleId, isActive) => apiPost(`/api/recurring-rules/${ruleId}/active`, { IsActive: isActive }),
  deleteRecurringRule: (ruleId) => apiDelete(`/api/recurring-rules/${ruleId}`),

  // ---- Parent: children (replaces raw fetch on child screens) ----
  getChildren: (parentId) => apiGet(`/parent/children/${parentId}`),

  // Create child — multipart form (replaces raw fetch in SetChildProfile.jsx)
  createChild: (formData) => apiPost('/parent/child', formData, {
    headers: { 'Content-Type': 'multipart/form-data' },
  }),

  // Update child — multipart form (replaces raw fetch in UpdateChildProfileScreen.jsx)
  updateChild: (childId, formData) => apiPut(`/parent/child/${childId}`, formData, {
    headers: { 'Content-Type': 'multipart/form-data' },
  }),

  // Delete child
  deleteChild: (childId) => apiDelete(`/parent/child/${childId}`),

  // ---- Notifications (replaces raw fetch in ParentNotifications.jsx) ----
  getNotifications: (userId, role) => apiGet(`/notifications?userId=${userId}&userRole=${role}`),
  markNotificationRead: (id) => apiPut(`/notifications/${id}/read`),
  clearNotifications: (userId, role) => apiDelete(`/notifications/clear?userId=${userId}&userRole=${role}`),

  // ---- Bids (parent-facing; see BidsController) ----
  getBidsForParent: (parentId) => apiGet(`/bids/parent/${parentId}`),
  acceptBid: (bidId) => apiPost(`/bids/accept/${bidId}`, {}),
  rejectBid: (bidId) => apiPost(`/bids/reject/${bidId}`, {}),

  // PHASE 11 REMOVAL: getLatestCryAlert is gone.
  // It called the legacy `GET /api/cry-detection/latest`, which read the STALE
  // EDMX CryAlert mapping and returned a RoomName the browser then treated as a
  // joinable media room. The endpoint and its service were deleted; cry state
  // is now read with getCryIncident(jobId, childId) below, which returns the
  // ACTIVE incident from the single live pipeline.


  // Submit a review for a completed job (replaces raw fetch in BabySitterDetails2.jsx)
  submitReview: (jobId, rating, comment) =>
    apiPost('/review/add', { Job_ID: jobId, Rating: rating, Comment: comment }),

  // ---- Auth: registration (public multipart; replaces raw fetch) ----
  registerParent: (formData) => apiPost('/parent/register', formData),
  registerSitter: (formData) => apiPost('/babysitter/register', formData),

  // ---- Sitter profile (public GET; replaces raw fetch in UpdateProfile.jsx) ----
  getSitterProfile: (sitterId) => apiGet(`/matching/babysitter/${sitterId}`),

  // ---- Sitter self-update (PUT api/babysitter/update/{sitterId}; PascalCase JSON) ----
  updateSitterProfile: (sitterId, payload) =>
    apiPut(`/babysitter/update/${sitterId}`, payload),

  // ---- Profile picture upload (POST api/images/upload) ----
  // Multipart body with a single "file" field. Returns { PictureAddress: "Sitters/<guid>.jpg" }.
  // Same shape/convention as createChild / updateChild above.
  uploadProfilePicture: (formData) => apiPost('/images/upload', formData, {
    headers: { 'Content-Type': 'multipart/form-data' },
  }),

  // ---- Parent: create job (replaces raw fetch in BabySitterDetails.jsx) ----
  createJob: (payload) => apiPost('/parent/create-job', payload),

  // ---- Parent: job list + single job fetch (used by MyJobs and BookingStatus) ----
  getParentJobs: (parentId) => apiGet(`/parent/jobs/${parentId}`),
  getJobById: (jobId) => apiGet(`/parent/job/${jobId}`),

  // ---- Active-job task management (Phase 2B) ----
  // GET /api/parent/jobs/{jobId}/tasks — read current task allocation
  getJobTasks: (jobId) => apiGet(`/parent/jobs/${jobId}/tasks`),
  // POST /api/parent/jobs/{jobId}/tasks — upsert tasks for a child
  updateJobTasks: (jobId, childId, tasks) =>
    apiPost(`/parent/jobs/${jobId}/tasks`, { ChildId: childId, Tasks: tasks }),
  // DELETE /api/parent/jobs/{jobId}/tasks/{childId} — remove all tasks for a child
  removeJobTasks: (jobId, childId) =>
    apiDelete(`/parent/jobs/${jobId}/tasks/${childId}`),

  // ---- Parent self-service profile (GET/PUT api/parent/{parentId}/profile; PascalCase JSON) ----
  // GET returns ParentProfileDto { Parent_ID, FullName, EmailAddress, Username,
  // PhoneNumber, PictureAddress, Address }; PUT accepts UpdateParentProfileDto
  // { FullName, PhoneNumber, PictureAddress, Address }.
  getParentProfile: (parentId) => apiGet(`/parent/${parentId}/profile`),
  updateParentProfile: (parentId, payload) =>
    apiPut(`/parent/${parentId}/profile`, payload),

  // ==========================================================================
  // PHASE 7 - Guardian connection, parent pause, parent DND
  // --------------------------------------------------------------------------
  // Every call below goes through the same apiGet/apiPost helpers, so the bearer
  // token is attached exactly like every other endpoint.
  //
  // SECURITY: the frontend is NEVER the authorization boundary. It cannot choose
  // who approves, whose DND is set, or how long a pause lasts - the backend DTOs
  // deliberately have no such fields. These wrappers therefore send SCOPE ONLY
  // ({ jobId, childId }) and let the server derive identity from the token.
  // Disabling a button or hiding a section is presentation only.
  // ==========================================================================

  // ---- Family / guardians ----
  // GET guardians of a child: [{ Parent_ID, FullName, Relation, IsPrimary,
  //                              CanApprovePause, IsCurrentUser }]
  getGuardians: (jobId, childId, config) =>
    apiGet(`/monitoring/guardians?jobId=${jobId}&childId=${childId}`, config),

  // POST a guardian invitation. `identifier` is a USERNAME or EMAIL, never a
  // Parent_ID. `relation` ("Father" | "Mother" | "Guardian") decides whether the
  // accepted guardian may approve a pause; the server assigns the capability.
  createGuardianInvitation: (childId, identifier, relation) =>
    apiPost('/monitoring/guardian-invitations', { childId, identifier, relation }),

  // GET only the authenticated account's invitations (no parentId parameter is
  // accepted by the server, so one parent cannot list another's).
  getMyGuardianInvitations: (config) => apiGet('/monitoring/guardian-invitations', config),
  acceptGuardianInvitation: (id) => apiPost(`/monitoring/guardian-invitations/${id}/accept`),
  rejectGuardianInvitation: (id) => apiPost(`/monitoring/guardian-invitations/${id}/reject`),
  cancelGuardianInvitation: (id) => apiDelete(`/monitoring/guardian-invitations/${id}`),

  // ---- Parent pause ----
  // Requesting pauses nothing yet: the OTHER guardian must approve, and only
  // then is the cry incident cancelled for exactly 150 seconds.
  requestPause: (jobId, childId) => apiPost('/monitoring/pause', { jobId, childId }),
  approvePause: (pauseId) => apiPost(`/monitoring/pause/${pauseId}/approve`),
  denyPause: (pauseId) => apiPost(`/monitoring/pause/${pauseId}/deny`),
  cancelPause: (pauseId) => apiDelete(`/monitoring/pause/${pauseId}`),
  // Returns the current pause with IsActive / SecondsRemaining, or null.
  getPause: (jobId, childId, config) => apiGet(`/monitoring/pause?jobId=${jobId}&childId=${childId}`, config),

  // ---- Parent DND ----
  // DND is PRESENTATION ONLY: the notification is still persisted and the cry
  // still escalates. Only the ringing/sound is suppressed client-side, and only
  // for the parent who enabled it. The other parent stays alertable.
  enableDnd: (jobId, childId) => apiPost('/monitoring/dnd', { jobId, childId }),
  // axios passes a DELETE body through the `data` key of the config object.
  disableDnd: (jobId, childId) => apiDelete('/monitoring/dnd', { data: { jobId, childId } }),
  getDndStates: (jobId, childId, config) => apiGet(`/monitoring/dnd?jobId=${jobId}&childId=${childId}`, config),

  // ==========================================================================
  // PHASE 15 & PHASE 2 — Family Guardians, Co-Parent Pairing, Emergency Escalation & Soothing Media
  // ==========================================================================
  getFamilyAccount: (config) => apiGet('/family/account', config),
  createPairingCode: (sharedChildIds, relation) =>
    apiPost('/family/pairing/code', { SharedChildIds: sharedChildIds, Relation: relation }),
  validatePairingCode: (code) => apiPost('/family/pairing/validate', { code }),
  acceptPairingCode: (code, acceptedChildIds, confirm, confirmUpgradeExistingGuardians) =>
    apiPost('/family/pairing/accept', { code, acceptedChildIds, confirm, confirmUpgradeExistingGuardians }),
  leaveFamily: (confirm) => apiPost('/family/leave', { confirm }),
  regenerateFamilyLinkingCode: () => apiPost('/family/account/regenerate-code'),
  joinFamily: (linkingCode, relation) => apiPost('/family/join', { linkingCode, relation }),
  getFamilyMembers: (config) => apiGet('/family/members', config),
  decideFamilyJoinRequest: (id, approve) => apiPost(`/family/members/${id}/decide`, { approve }),
  revokeFamilyMember: (id) => apiDelete(`/family/members/${id}`),
  setEmergencyContact: (id, isEmergencyContact, priority, timeoutSeconds) =>
    apiPost(`/family/members/${id}/emergency`, { isEmergencyContact, priority, timeoutSeconds }),
  removeEmergencyContact: (id) => apiDelete(`/family/members/${id}/emergency`),
  reorderEmergencyContacts: (updates) => apiPost('/family/emergency/reorder', updates),
  getFamilyChildren: (config) => apiGet('/family/children', config),

  // ---- Phase 3: Emergency Guardian Management ----
  // GET /api/family/guardians?childId=  — guardians for a child with priority + CanApprovePause
  getEmergencyGuardians: (childId, config) =>
    apiGet(`/family/guardians?childId=${childId}`, config),

  // POST /api/family/guardians  — add an emergency guardian for a child
  addEmergencyGuardian: (childId, relation, priority, timeoutSeconds, guardianParentId) =>
    apiPost('/family/guardians', { childId, relation, priority, timeoutSeconds, guardianParentId }),

  // DELETE /api/family/guardians/{guardianParentId}?childId=  — remove guardian from child
  removeEmergencyGuardian: (guardianParentId, childId) =>
    apiDelete(`/family/guardians/${guardianParentId}?childId=${childId}`),

  // PUT /api/family/guardians/{guardianParentId}/pause-permission  — toggle child-specific CanApprovePause
  setGuardianPausePermission: (guardianParentId, childId, canApprovePause) =>
    apiPut(`/family/guardians/${guardianParentId}/pause-permission`, {
      ChildId: childId,
      CanApprovePause: Boolean(canApprovePause),
    }),

  // PUT /api/family/guardians/{guardianParentId}/escalation  — set child-specific priority (1..3 or null) & timeout (15..180s)
  setChildGuardianEscalation: (guardianParentId, childId, emergencyPriority, emergencyTimeoutSeconds) =>
    apiPut(`/family/guardians/${guardianParentId}/escalation`, {
      ChildId: childId,
      EmergencyPriority: emergencyPriority === '' || emergencyPriority === null ? null : Number(emergencyPriority),
      EmergencyTimeoutSeconds: Number(emergencyTimeoutSeconds),
    }),

  // PUT /api/family/children/{childId}/guardians/reorder  — atomically reorder child-specific guardian priorities & timeouts
  reorderChildGuardians: (childId, items) =>
    apiPut(`/family/children/${childId}/guardians/reorder`, { Items: items }),
  // PUT /api/family/parents/reorder — atomically reorder parent-tier contacts & timeouts (Primary Parent only)
  reorderParentContacts: (items) =>
    apiPut('/family/parents/reorder', { Items: items }),
  // GET /api/family/children/{childId}/escalation-sequence — authoritative ordered escalation sequence
  getChildEscalationSequence: (childId, config) =>
    apiGet(`/family/children/${childId}/escalation-sequence`, config),
  // Emergency Guardian Pairing Code
  // POST /api/family/emergency-guarding/pairing-code - generate a 5-min single-use pairing code for 1..N children
  generateEmergencyGuardianPairingCode: (childIdsOrId, relation) => {
    const childIds = Array.isArray(childIdsOrId)
      ? childIdsOrId.map((id) => Number(id)).filter((id) => id > 0)
      : childIdsOrId
        ? [Number(childIdsOrId)].filter((id) => id > 0)
        : [];
    return apiPost(`/family/emergency-guarding/pairing-code`, {
      ChildId: childIds[0] || 0,
      ChildIds: childIds,
      Relation: relation,
    });
  },
  // POST /api/family/emergency-guarding/pairing/validate - read-only preview for the guardian
  // before accepting (children + relationship + expiry). Does not redeem or mutate state.
  validateEmergencyGuardianPairingCode: (code) =>
    apiPost(`/family/emergency-guarding/pairing/validate`, { code }),
  // POST /api/family/emergency-guarding/pairing/accept - accept the pairing code (guardian)
  acceptEmergencyGuardianPairingCode: (code, confirm, acceptedChildIds) =>
    apiPost(`/family/emergency-guarding/pairing/accept`, {
      code,
      confirm,
      acceptedChildIds: Array.isArray(acceptedChildIds) ? acceptedChildIds : undefined,
    }),

  // Unified Family Account Pairing abstraction:
  // Routes Father/Mother -> CoParent workflow; all other relationships -> Emergency Guardian workflow.
  generateFamilyInvitationCode: async ({ selectedChildIds, childId, relation, customRelation }) => {
    const childIds = Array.isArray(selectedChildIds)
      ? selectedChildIds.map((id) => Number(id)).filter((id) => id > 0)
      : childId
        ? [Number(childId)].filter((id) => id > 0)
        : [];

    if (childIds.length === 0) {
      throw new Error('Please select at least one child before generating an invitation code.');
    }
    const cleanRelation = (relation || '').trim();
    if (!cleanRelation) {
      throw new Error('Please select who you are inviting.');
    }

    const isCoParent = cleanRelation === 'Father' || cleanRelation === 'Mother';
    if (isCoParent) {
      const res = await API.createPairingCode(childIds, cleanRelation);
      return { ...res, accessType: 'CoParent', relation: cleanRelation };
    }

    let resolvedRelation = cleanRelation;
    if (cleanRelation === 'Other') {
      const trimmedCustom = (customRelation || '').trim();
      if (!trimmedCustom || trimmedCustom.length < 2) {
        throw new Error('Please specify your relationship with the child (at least 2 characters).');
      }
      if (trimmedCustom.length > 50) {
        throw new Error('Relationship must be 50 characters or fewer.');
      }
      resolvedRelation = trimmedCustom;
    }

    const res = await API.generateEmergencyGuardianPairingCode(childIds, resolvedRelation);
    return { ...res, accessType: 'EmergencyGuardian', relation: resolvedRelation };
  },

  resolveInvitationType: (code) => apiPost('/family/invitation/resolve', { code }),
  getMyGuardianChildAccess: (config) => apiGet('/family/guardian-access', config),

  validateFamilyInvitationCode: async (code) => {
    const cleaned = (code || '').trim().toUpperCase();
    if (!cleaned) {
      throw new Error('Please enter an invitation code.');
    }

    // Step 1: Server-side purpose resolution (no guessing or blind Co-Parent fallback)
    const resolved = await API.resolveInvitationType(cleaned);

    if (resolved?.InvitationType === 'CoParent') {
      const coParentPreview = await API.validatePairingCode(cleaned);
      return {
        ...coParentPreview,
        accessType: 'CoParent',
        relation: 'Co-Parent',
      };
    }

    if (resolved?.InvitationType === 'EmergencyGuardian') {
      const guardianPreview = await API.validateEmergencyGuardianPairingCode(cleaned);
      return {
        ...guardianPreview,
        accessType: 'EmergencyGuardian',
        relation: guardianPreview.Relation,
      };
    }

    throw new Error('The pairing code is invalid or expired.');
  },

  acceptFamilyInvitationCode: async ({ code, accessType, previewData, consentUpgrades }) => {
    const cleaned = (code || '').trim().toUpperCase();
    if (!cleaned) {
      throw new Error('Invitation code is required.');
    }

    if (accessType === 'CoParent') {
      const childIds = (previewData?.SharedChildren || []).map((c) => c.ChildId);
      return API.acceptPairingCode(cleaned, childIds, true, Boolean(consentUpgrades));
    }

    if (accessType === 'EmergencyGuardian') {
      const childIds = Array.isArray(previewData?.Children) && previewData.Children.length > 0
        ? previewData.Children.map((c) => c.ChildId)
        : previewData?.ChildId
          ? [previewData.ChildId]
          : undefined;
      return API.acceptEmergencyGuardianPairingCode(cleaned, true, childIds);
    }

    throw new Error('Unsupported invitation type.');
  },

  // Soothing Media
  uploadSoothingMedia: (childId, formData) =>
    apiPost(`/family/children/${childId}/soothing-media`, formData),
  getSoothingMedia: (childId, config) => apiGet(`/family/children/${childId}/soothing-media`, config),
  getSoothingMediaBlob: (childId) =>
    apiClient.get(`/family/children/${childId}/soothing-media/stream`, { responseType: 'blob' }).then((res) => res.data),
  deleteSoothingMedia: (childId) => apiDelete(`/family/children/${childId}/soothing-media`),

  // Cry Escalation
  triggerCryEscalation: (childId, jobId, alertId) =>
    apiPost('/family/escalation/trigger', { childId, jobId, alertId }),
  triggerTestCryAlert: (childId) =>
    apiPost(`/family/children/${childId}/test-cry-alert`, {}),
  advanceTestCryAlert: (alertId) =>
    apiPost(`/family/escalation/${alertId}/advance-test`, {}),
  acknowledgeCryEscalation: (alertId) =>
    apiPost(`/family/escalation/${alertId}/acknowledge`),
  processDueCryEscalations: () => apiPost('/family/escalation/process'),
  getCryEscalationStatus: (alertId, config) => apiGet(`/family/escalation/${alertId}`, config),
  getActiveCryEscalationForChild: (childId, config) =>
    apiGet(`/family/children/${childId}/active-escalation`, config),
  getCryEscalationHistory: (alertId, config) => apiGet(`/family/escalation/${alertId}/history`, config),

  // ==========================================================================
  // PHASE 3/4/5/6 + PHASE 8 - monitoring session, heartbeat and cry incident
  // --------------------------------------------------------------------------
  // These endpoints were implemented and verified in Phases 3-6 but had NO
  // frontend consumer until Phase 8, so they are wired here for the first time.
  //
  // E2E flow they participate in:
  //   component -> these methods -> MonitoringController -> MonitoringAccess
  //             -> MonitoringService / CryIncidentService -> DB state -> UI
  //
  // SECURITY: like every Phase 7 call, the body carries SCOPE ONLY
  // ({ jobId, childId }). There is deliberately no field for the acting user,
  // the session id, the escalation stage or a timestamp - the backend derives
  // the caller from the bearer token, resolves the Active session itself, and
  // owns every clock. React never decides who is allowed, when T+5/T+15 fire,
  // or whether an incident is open.
  // ==========================================================================

  // ---- Monitoring session (Phase 3) ----
  // Starts (or idempotently returns) the ACTIVE session for one child of a job.
  // Backend rule: requires MonitoringAccess (guardian / assigned sitter + job
  // In Progress + child in JobChildren). Failures: 400 bad ids, 403 not
  // authorized / job not In Progress, 404 unknown job or child.
  startMonitoringSession: (jobId, childId) =>
    apiPost('/monitoring/session/start', { jobId, childId }),

  // Reads the session AND (Phase 5/6 sweep-on-poll) advances any DUE cry
  // escalation for it, so one call renders the whole monitoring view.
  // Phase 7 also returns IsPaused / PauseSecondsRemaining here, which is how
  // the SITTER sees the pause without any sitter-specific pause endpoint.
  // Failures: 404 when the (job, child) never had a session; 403 otherwise.
  getMonitoringSession: (jobId, childId) =>
    apiGet(`/monitoring/session?jobId=${jobId}&childId=${childId}`),

  // Ends the session (Phase 3). Phase 5/6 cancels its still-active cry
  // incidents, and Phase 7 invalidates any pending/approved pause and DND.
  endMonitoringSession: (jobId, childId) =>
    apiPost('/monitoring/session/end', { jobId, childId }),

  // ---- Heartbeat (Phase 4) ----
  // Proves this participant is still communicating. WHICH timestamp is stamped
  // comes from the authenticated role, never from the body. Response is only
  // { ok, serverTimeUtc }. The client never derives Connected/Lost itself - it
  // renders ParentConnection / SitterConnection returned by the session GET.
  sendMonitoringHeartbeat: (jobId, childId) =>
    apiPost('/monitoring/session/heartbeat', { jobId, childId }),

  // ---- Cry incident (Phase 5/6) ----
  // Creates the incident, or returns the already-open one with Reused=true
  // (dedupe, so a repeatedly firing detector cannot create an alert storm).
  // Callers poll getCryIncident instead; this exists for the detector path.
  reportCry: (jobId, childId) => apiPost('/monitoring/cry', { jobId, childId }),

  // ---- PHASE 14: feeding-video recording request ----
  // Asks the backend to create ONE feeding-recording request for this
  // Job+Child. The SERVER generates the PublicId and decides the request
  // state; the client never invents either, and never names a file.
  //
  // Scope only, exactly like every other monitoring call here. There is no
  // user id, role or ownership field: the caller is taken from the bearer
  // token and permission is decided by MonitoringAccess.Check server-side.
  //
  // Failures:
  //   403 - not authorized for this job/child, or the job is not in progress
  //   409 - a recording is already in flight (duplicate press), or the job ended
  //   503 - feeding-video storage is not configured on the server
  //
  // PHASE 3 CORRECTION - the 409 message used to be LOST.
  //   apiClient's response interceptor runs normalizeApiError(), which flattens
  //   the axios error to { message, status } and, for a 409 with a raw STRING
  //   body (which is exactly what this endpoint returns), matches none of its
  //   copy branches - so callers only ever saw axios's generic "Request failed
  //   with status code 409". The server's semantic copy survives on
  //   originalError.response.data, so it is recovered HERE and rethrown on an
  //   enriched error with .status and .serverMessage. That is what lets the UI
  //   show the real "already being recorded" line as an amber warning instead
  //   of a generic red failure (or, worse, a green success).
  requestFeedingVideo: async (jobId, childId) => {
    try {
      return await apiPost('/independent-monitoring/feeding/request', { jobId, childId });
    } catch (err) {
      const raw = err?.originalError?.response;
      const body = raw?.data;
      const serverMessage = typeof body === 'string' && body.trim()
        ? body.trim()
        : (body?.Message || body?.message || null);
      const failure = new Error(
        serverMessage || err?.message || 'The feeding video could not be requested.'
      );
      failure.status = raw?.status ?? err?.status ?? null;
      failure.serverMessage = serverMessage;
      throw failure;
    }
  },

  // ENDPOINT  GET /api/independent-monitoring/feeding/history?jobId=&childId=
  // PURPOSE   Feeding-video history for ONE authorized (job, child) scope,
  //           newest first. Rows come back as FeedingVideoDto: { Id, JobId,
  //           ChildId, Status, RequestedAtUtc, CompletedAtUtc, DurationSeconds,
  //           FileSizeBytes, IsPlayable, PlaybackUrl }.
  // STATE     None. Read-only.
  // FAILURE   403 - includes the current backend rule that the JOB must still
  //           be In Progress (MonitoringAccess Rule 3). Callers must treat that
  //           as "history not available right now", never as an empty list and
  //           never as an error to retry blindly. (Backend follow-up is
  //           tracked separately; the Phase 3 UI does not weaken this rule.)
  getFeedingHistory: (jobId, childId) =>
    apiGet(`/independent-monitoring/feeding/history?jobId=${jobId}&childId=${childId}`),

  // Playback of a COMPLETED feeding video.
  //
  // WHY NOT <video src>: the streaming endpoint requires
  // Authorization: Bearer, and a media element can never send that header.
  // The audited transport is therefore: authenticated fetch (arraybuffer) ->
  // Blob -> object URL -> <video> -> revoke the object URL on close. The
  // bytes never touch localStorage, and the URL dies with the player.
  getFeedingVideoBlob: async (playbackUrl) => {
    const res = await apiClient.get(playbackUrl, { responseType: 'arraybuffer' });
    return res.data;
  },

  // ---- PHASE 11: server-issued media + guardian-aware discovery ----

  // ENDPOINT  GET /api/monitoring/media?jobId=&childId= (jobId optional for parents)
  // PURPOSE   Ask the server for a media session for this monitoring scope. The
  //           server runs MonitoringAccess first, then derives the SFU room from
  //           the active session. This is the ONLY sanctioned way to get a room -
  //           never derive one on the client.
  // REQUEST   childId and optional jobId. No actor, no role, no token from the client.
  // RESPONSE  { Configured, Reason, ServerUrl, RoomId, JoinPath, Role,
  //             DisplayName, CanPublish, MonitorSessionId } - a MiroTalk SFU join
  //             description. There is NO provider token and no room salt.
  //           Configured=false is a NORMAL 200 while no media provider is
  //           configured on the deployment. The UI must then show an honest
  //           "live video unavailable" message and render no video at all.
  // FAILURE   403/404 => not authorised to watch this child (show that plainly);
  //           404 may also mean no ACTIVE monitoring session exists.
  // STATE     None. Read-only; creates no session and writes nothing.
  getMonitoringMedia: (jobId, childId) =>
    apiGet(`/monitoring/media?${jobId ? `jobId=${jobId}&` : ''}childId=${childId}`),

  // ENDPOINT  GET /api/monitoring/accessible-scopes
  // PURPOSE   Discover which (job, child) pairs THIS user may monitor now.
  //           Fixes the co-parent gap: a guardian of the other parent's child is
  //           authorized by MonitoringAccess, but "jobs I own" never surfaced it.
  // REQUEST   none - the caller is taken from the bearer token.
  // RESPONSE  AccessibleMonitoringScopeDto[] = { JobId, ChildId, ChildName,
  //           JobStatus, Via, HasActiveSession }
  //           This is DISCOVERY, not a grant: every real monitoring action still
  //           re-runs MonitoringAccess on the server.
  // FAILURE   400 when the authenticated id is missing.
  // STATE     None. Read-only.
  getAccessibleMonitoringScopes: () => apiGet('/monitoring/accessible-scopes'),

  // Reads the ACTIVE incident (Open/Acknowledged) or the latest one as history,
  // and drives the due-escalation sweep for the caller's own session.
  // Shape: { Status, EscalationStage, SitterResponse, NextEscalationDueAt, ... }
  // React TRANSLATES these into words; it must not reimplement the timing.
  getCryIncident: (jobId, childId) =>
    apiGet(`/monitoring/cry?jobId=${jobId}&childId=${childId}`),

  // Sitter "I'm going to the child": acknowledges the incident and postpones the
  // PARENT escalation to max(created+15s, response+10s). Idempotent. Sitter-only.
  sitterGoingToChild: (jobId, childId) =>
    apiPost('/monitoring/cry/going-to-child', { jobId, childId }),

  // Sitter "with child": resolves the incident (terminal). A cancelled incident
  // can never be resolved (400) - for example one a pause already cancelled.
  sitterWithChild: (jobId, childId) =>
    apiPost('/monitoring/cry/with-child', { jobId, childId }),

  // Workstream B: Global babysitter availability pause/resume
  getSitterAvailabilityStatus: () => apiGet('/babysitter/availability-status'),
  pauseSitterAvailability: () => apiPost('/babysitter/availability-status/pause', {}),
  resumeSitterAvailability: () => apiPost('/babysitter/availability-status/resume', {}),

  // Phase 7: Authoritative sitter work area & service radius
  getSitterWorkArea: () => apiGet('/babysitter/work-area'),
  saveSitterWorkArea: (payload) => apiPut('/babysitter/work-area', payload),

  // Phase 5D (G5/G6): Individual calendar days off
  getSitterDaysOff: (from = null, to = null) => {
    const params = new URLSearchParams();
    if (from) params.set('from', from);
    if (to) params.set('to', to);
    const qs = params.toString();
    return apiGet(`/babysitter/days-off${qs ? `?${qs}` : ''}`);
  },
  addSitterDayOff: (offDate, reason = null) =>
    apiPost('/babysitter/days-off', { OffDate: offDate, Reason: reason }),
  removeSitterDayOff: (offDate) =>
    apiDelete(`/babysitter/days-off/${encodeURIComponent(offDate)}`),

  // Individual date-specific custom availability intervals (separate from weekly recurring rules)
  getCustomDateIntervals: (params = {}) => {
    const q = new URLSearchParams();
    if (params.from) q.set('from', params.from);
    if (params.to) q.set('to', params.to);
    const qs = q.toString();
    return apiGet(`/babysitter/custom-dates${qs ? `?${qs}` : ''}`);
  },
  saveCustomDateInterval: (payload) =>
    apiPost('/babysitter/custom-dates', payload),
  saveUpcomingDayAvailability: (payload) =>
    apiPost('/babysitter/custom-dates/upcoming', payload),
  deleteCustomDateInterval: (intervalId) =>
    apiDelete(`/babysitter/custom-dates/${intervalId}`),

  // Final Completion Additive APIs (/api/lc/*)
  quoteCancellation: (payload) => apiPost('/lc/cancellation/quote', payload),
  getSubstitutes: () => apiGet('/lc/substitutes'),
  addSubstitute: (payload) => apiPost('/lc/substitutes', payload),
  requestSubstitution: (payload) => apiPost('/lc/substitutes/request', payload),
  decideSubstitution: (requestId, payload) => apiPost(`/lc/substitutes/${requestId}/decide`, payload),
  createUrgentDayOff: (payload) => apiPost('/lc/urgent-day-off', payload),
  sendQuickReassurance: (payload) => apiPost('/lc/reassurance', payload),
  getQuickReassurance: (jobId) => apiGet(`/lc/reassurance/${jobId}`),
  getAlertPreferences: () => apiGet('/lc/alert-preferences'),
  saveAlertPreferences: (payload) => apiPut('/lc/alert-preferences', payload),
  addParentInstruction: (payload) => apiPost('/lc/instructions', payload),
  getJobInstructions: (jobId) => apiGet(`/lc/instructions/${jobId}`),
  getCancellationCompensationEarnings: () => apiGet('/lc/earnings/cancellation-compensation'),
  listTaskEvidence: (jobId) => apiGet(`/lc/task-evidence/${jobId}`),
  uploadTaskEvidence: (formData) => apiPost('/lc/task-evidence', formData),
  requestNurseryTaskEvidence: (payload) => apiPost('/lc/task-evidence/request', payload),
  stopNurseryTaskEvidence: (publicId) => apiPost(`/lc/task-evidence/request/${publicId}/stop`, {}),
  listNurseryTaskEvidenceRequests: (jobId) => apiGet(`/lc/task-evidence/requests/${jobId}`),
  createSitterShareLink: (sitterId) => apiPost(`/lc/share-sitter/${sitterId}`, {}),
  resolveSitterShareLink: (token) => apiGet(`/lc/shared-sitter/${encodeURIComponent(token)}`),
  upsertCryCallInvitation: (payload) => apiPost('/lc/cry-call', payload),

  // Phase 5E: Persistent Parent OSM Home Location
  getParentHomeLocation: () => apiGet('/parent/home-location'),
  saveParentHomeLocation: (payload) => apiPut('/parent/home-location', payload),

  // Workstream C: Controlled booking time extensions
  getJobExtensions: (jobId) => apiGet(`/jobs/${jobId}/extensions`),
  requestJobExtension: (jobId, additionalMinutes) =>
    apiPost(`/jobs/${jobId}/extensions/request`, { AdditionalMinutes: additionalMinutes }),
  acceptJobExtension: (jobId, extensionId) =>
    apiPost(`/jobs/${jobId}/extensions/${extensionId}/accept`, {}),
  rejectJobExtension: (jobId, extensionId, reason = null) =>
    apiPost(`/jobs/${jobId}/extensions/${extensionId}/reject`, { Reason: reason }),

  // Workstream A (Phase 3): Babysitter task completion
  getJobTasksForParticipant: (jobId) => apiGet(`/jobs/${jobId}/tasks`),
  completeJobTask: (jobId, childId, taskId) =>
    apiPost(`/jobs/${jobId}/tasks/complete`, { ChildId: childId, TaskId: taskId }),

  // Workstream C (Phase 3): Manual parent-triggered soothing playback on paired nursery device
  triggerManualSoothingPlayback: (childId) =>
    apiPost(`/family/children/${childId}/soothing-media/play`, {}),

  // Phase 4A: Persistent parent favorites & blocked sitters
  getFavorites: () => apiGet('/parent/favorites'),
  addFavorite: (sitterId) => apiPost(`/parent/favorites/${sitterId}`, {}),
  removeFavorite: (sitterId) => apiDelete(`/parent/favorites/${sitterId}`),

  getBlockedSitters: () => apiGet('/parent/blocked-sitters'),
  blockSitter: (sitterId, reason = null) =>
    apiPost(`/parent/blocked-sitters/${sitterId}`, reason ? { Reason: reason } : {}),
  unblockSitter: (sitterId) => apiDelete(`/parent/blocked-sitters/${sitterId}`),

  // Phase 4B: Intelligent babysitter recommendations
  getRecommendations: (params = {}) => {
    const qs = new URLSearchParams();
    Object.entries(params || {}).forEach(([k, v]) => {
      if (v !== undefined && v !== null && v !== '') qs.append(k, String(v));
    });
    const suffix = qs.toString() ? `?${qs.toString()}` : '';
    return apiGet(`/matching/recommendations${suffix}`);
  },

  // Phase 5A: Per-child eligibility for a babysitter as of serviceDate
  getChildEligibility: (sitterId, serviceDate = null) =>
    apiGet(`/matching/babysitter/${sitterId}/child-eligibility${serviceDate ? `?serviceDate=${encodeURIComponent(serviceDate)}` : ''}`),

  // Phase 4C: Simulated payment & earnings ledger
  getJobPaymentStatus: (jobId) => apiGet(`/jobs/${jobId}/payment`),
  simulateJobPayment: (jobId, payload = {}) => apiPost(`/jobs/${jobId}/payment/simulate`, payload),
  getSitterPaymentTransactions: (sitterId) => apiGet(`/babysitter/earnings/${sitterId}/transactions`),
  getParentPayments: () => apiGet('/parent/payments'),
};

export default API;
