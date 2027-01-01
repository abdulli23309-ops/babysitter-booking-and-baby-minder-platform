using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web;
using System.Web.Http;
using WebApplication2.DTOs;
using WebApplication2.Infrastructure;
using WebApplication2.Services.Implementations;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Controllers
{
    [RoutePrefix("api/family")]
    public class FamilyController : ApiController
    {
        private readonly IFamilyService _familyService;
        private readonly ICryEscalationService _escalationService;
        private readonly ISoothingMediaService _mediaService;

        public FamilyController() : this(new FamilyService(), new CryEscalationService(), new SoothingMediaService())
        {
        }

        public FamilyController(
            IFamilyService familyService,
            ICryEscalationService escalationService,
            ISoothingMediaService mediaService)
        {
            _familyService = familyService ?? throw new ArgumentNullException(nameof(familyService));
            _escalationService = escalationService ?? throw new ArgumentNullException(nameof(escalationService));
            _mediaService = mediaService ?? throw new ArgumentNullException(nameof(mediaService));
        }

        // =================================================================
        // FAMILY ACCOUNT & PAIRING
        // =================================================================

        [HttpGet]
        [Route("account")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetFamilyAccount()
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _familyService.GetFamilyAccount(userId);
                return Ok(result ?? new FamilyAccountDto { HasFamily = false });
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetFamilyAccount: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpGet]
        [Route("members")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetFamilyMembers()
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var members = _familyService.GetFamilyMembers(userId);
                return Ok(members ?? Enumerable.Empty<FamilyMemberDto>());
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetFamilyMembers: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        [Route("invitation/resolve")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult ResolveInvitationType([FromBody] ValidatePairingCodeRequestDto request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest("Pairing code is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _familyService.ResolveInvitationType(request.Code, userId);
                return Ok(result);
            }
            catch (RateLimitLockoutException ex)
            {
                return Content((HttpStatusCode)429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ResolveInvitationType: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "The pairing code could not be validated." });
            }
        }

        [HttpGet]
        [Route("guardian-access")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetMyGuardianChildAccess()
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var accessList = _familyService.GetMyGuardianChildAccess(userId);
                return Ok(accessList);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetMyGuardianChildAccess: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not load guardian access." });
            }
        }

        [HttpPost]
        [Route("pairing/code")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult CreatePairingCode([FromBody] CreatePairingCodeRequestDto request)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(request?.Relation))
                {
                    var rel = request.Relation.Trim();
                    if (!string.Equals(rel, RelationshipOptions.Father, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(rel, RelationshipOptions.Mother, StringComparison.OrdinalIgnoreCase))
                    {
                        return BadRequest("Co-Parent pairing codes can only be created for Father or Mother.");
                    }
                }

                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _familyService.CreatePairingCode(userId, request?.SharedChildIds);
                return Ok(result);
            }
            catch (RateLimitLockoutException ex)
            {
                return Content((HttpStatusCode)429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.CreatePairingCode: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "An internal error occurred. Please try again later." });
            }
        }

        [HttpPost]
        [Route("pairing/validate")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult ValidatePairingCode([FromBody] ValidatePairingCodeRequestDto request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest("Pairing code is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var preview = _familyService.ValidatePairingCode(request.Code, userId);
                return Ok(preview);
            }
            catch (RateLimitLockoutException ex)
            {
                return Content((HttpStatusCode)429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ValidatePairingCode: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "An internal error occurred. Please try again later." });
            }
        }

        [HttpPost]
        [Route("pairing/accept")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult AcceptPairingCode([FromBody] AcceptPairingCodeRequestDto request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest("Pairing code is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _familyService.AcceptPairingCode(
                    request.Code,
                    request.AcceptedChildIds,
                    request.Confirm,
                    request.ConfirmUpgradeExistingGuardians,
                    userId);
                return Ok(result);
            }
            catch (RateLimitLockoutException ex)
            {
                return Content((HttpStatusCode)429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.AcceptPairingCode: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "An internal error occurred. Please try again later." });
            }
        }

        [HttpPost]
        [Route("leave")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult LeaveFamily([FromBody] LeaveFamilyRequestDto request)
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _familyService.LeaveFamily(userId, request?.Confirm ?? false);
                return Ok(result);
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.LeaveFamily: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "An internal error occurred. Please try again later." });
            }
        }

        // =================================================================
        // LEGACY RETIRED ENDPOINTS (410 GONE)
        // =================================================================

        [HttpPost]
        [Route("account/regenerate-code")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult RegenerateLinkingCode()
        {
            return Content(HttpStatusCode.Gone, new { message = "Legacy code generation deprecated. Use /api/family/pairing/code." });
        }

        [HttpPost]
        [Route("join")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult RequestJoinFamily([FromBody] JoinFamilyRequestDto request)
        {
            return Content(HttpStatusCode.Gone, new { message = "Legacy join endpoint deprecated. Use /api/family/pairing/accept." });
        }

        [HttpPost]
        [Route("members/{id:int}/decide")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult DecideJoinRequest(int id, [FromBody] DecideJoinRequestDto request)
        {
            return Content(HttpStatusCode.Gone, new { message = "Legacy decide endpoint deprecated. Pairing is atomic and requires mutual consent." });
        }

        [HttpDelete]
        [Route("members/{id:int}")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult RevokeMember(int id)
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                _familyService.RevokeMember(id, userId);
                return Ok(new { success = true, message = "Family member access revoked." });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.RevokeMember: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        [Route("members/{id:int}/emergency")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult SetEmergencyContact(int id, [FromBody] SetEmergencyContactDto request)
        {
            if (request == null)
                return BadRequest("Request body is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var updated = _familyService.SetEmergencyContact(
                    id, request.IsEmergencyContact, request.Priority, request.TimeoutSeconds, userId);
                return Ok(updated);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Content(HttpStatusCode.BadRequest, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.SetEmergencyContact: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpDelete]
        [Route("members/{id:int}/emergency")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult RemoveEmergencyContact(int id)
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var updated = _familyService.SetEmergencyContact(id, false, null, null, userId);
                return Ok(updated);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.RemoveEmergencyContact: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        [Route("emergency/reorder")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult ReorderEmergencyContacts([FromBody] List<EmergencyPriorityUpdateDto> updates)
        {
            if (updates == null || updates.Count == 0)
                return BadRequest("Updates list is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var members = _familyService.ReorderEmergencyContacts(updates, userId);
                return Ok(members);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ReorderEmergencyContacts: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        // =================================================================
        // PHASE 3 - EMERGENCY GUARDIAN MANAGEMENT
        // =================================================================

        [HttpGet]
        [Route("guardians")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetEmergencyGuardians(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var guardians = _familyService.GetEmergencyGuardians(userId, childId);
                return Ok(guardians);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetEmergencyGuardians: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        [Route("guardians")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult AddEmergencyGuardian([FromBody] AddEmergencyGuardianRequestDto request)
        {
            if (request == null || request.ChildId <= 0)
                return BadRequest("Child ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var familyMemberId = _familyService.AddEmergencyGuardian(
                    userId, request.ChildId, request.Relation, request.Priority, request.TimeoutSeconds, request.GuardianParentId);
                return Ok(new { FamilyMemberId = familyMemberId, Success = true });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Content(HttpStatusCode.BadRequest, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.AddEmergencyGuardian: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpPut]
        [Route("guardians/{guardianParentId:int}/escalation")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult SetChildGuardianEscalation(int guardianParentId, [FromBody] SetChildGuardianEscalationDto request)
        {
            if (request == null || request.ChildId <= 0)
                return BadRequest("Child ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var updated = _familyService.SetChildGuardianEscalation(
                    userId, request.ChildId, guardianParentId, request.EmergencyPriority, request.EmergencyTimeoutSeconds);
                return Ok(updated);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.SetChildGuardianEscalation: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not update guardian escalation settings." });
            }
        }

        [HttpPut]
        [Route("children/{childId:int}/guardians/reorder")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult ReorderChildGuardians(int childId, [FromBody] ReorderChildGuardiansRequestDto request)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");
            if (request == null || request.Items == null || request.Items.Count == 0)
                return BadRequest("At least one guardian configuration item is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var updatedList = _familyService.ReorderChildGuardians(userId, childId, request.Items);
                return Ok(updatedList);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ReorderChildGuardians: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not reorder child guardians." });
            }
        }

        [HttpPut]
        [Route("guardians/{guardianParentId:int}/pause-permission")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult SetGuardianPausePermission(int guardianParentId, [FromBody] SetGuardianPausePermissionDto request)
        {
            if (request == null || request.ChildId <= 0)
                return BadRequest("Child ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var updated = _familyService.SetGuardianPausePermission(userId, request.ChildId, guardianParentId, request.CanApprovePause);
                if (!updated)
                    return NotFound();
                return Ok(new { Success = true, ChildId = request.ChildId, GuardianParentId = guardianParentId, CanApprovePause = request.CanApprovePause });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.SetGuardianPausePermission: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpDelete]
        [Route("guardians/{guardianParentId:int}")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult RemoveEmergencyGuardian(int guardianParentId, int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _familyService.RemoveEmergencyGuardian(userId, childId, guardianParentId);
                return Ok(new { Success = result, Message = result ? "Guardian removed from child." : "Guardian not found for this child." });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.RemoveEmergencyGuardian: {0}", ex);
                return BadRequest(ex.Message);
            }
        }
        // ================================================================
        // EMERGENCY GUARDIAN PAIRING CODE
        // ================================================================

        [HttpPost]
        [Route("emergency-guarding/pairing-code")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult CreateEmergencyGuardianPairingCode([FromBody] EmergencyGuardianPairingCodeRequestDto request)
        {
            if (request == null)
                return BadRequest("At least one valid child is required.");

            List<int> childIds = (request.ChildIds != null && request.ChildIds.Count > 0)
                ? request.ChildIds
                : (request.ChildId > 0 ? new List<int> { request.ChildId } : new List<int>());

            if (childIds.Count == 0)
                return BadRequest("At least one valid child is required.");

            int parentId = ClaimsPrincipalHelper.GetUserId();

            try
            {
                var result = _familyService.CreateEmergencyGuardianPairingCode(parentId, childIds, request.Relation);
                return Ok(result);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.CreateEmergencyGuardianPairingCode: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "A pairing code could not be created." });
            }
        }

        [HttpPost]
        [Route("emergency-guarding/pairing/accept")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult AcceptEmergencyGuardianPairingCode([FromBody] EmergencyGuardianPairingAcceptRequestDto request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest("Pairing code is required.");

            int parentId = ClaimsPrincipalHelper.GetUserId();

            try
            {
                // Identity is derived solely from the authenticated session (parentId above).
                // The relationship and child list are taken from the stored invitation, never from the client.
                var result = _familyService.AcceptEmergencyGuardianPairingCode(request.Code, parentId, request.AcceptedChildIds);
                return Ok(result);
            }
            catch (RateLimitLockoutException ex)
            {
                return Content((HttpStatusCode)429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.AcceptEmergencyGuardianPairingCode: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "The pairing code is invalid or expired." });
            }
        }



        [HttpPost]
        [Route("emergency-guarding/pairing/validate")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult ValidateEmergencyGuardianPairingCode([FromBody] EmergencyGuardianPairingValidateRequestDto request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Code))
                return BadRequest("Pairing code is required.");

            int parentId = ClaimsPrincipalHelper.GetUserId();

            try
            {
                var preview = _familyService.ValidateEmergencyGuardianPairingCode(request.Code, parentId);
                if (!preview.Valid)
                    return BadRequest(preview.Message);
                return Ok(preview);
            }
            catch (RateLimitLockoutException ex)
            {
                return Content((HttpStatusCode)429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ValidateEmergencyGuardianPairingCode: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "The pairing code could not be validated." });
            }
        }

        [HttpPut]
        [Route("parents/reorder")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult ReorderParentContacts([FromBody] ReorderParentContactsRequestDto request)
        {
            if (request == null || request.Items == null || request.Items.Count == 0)
                return BadRequest("At least one parent contact item is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var updated = _familyService.ReorderParentContacts(userId, request.Items);
                return Ok(updated);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (ConflictException ex)
            {
                return Content(HttpStatusCode.Conflict, new { message = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ReorderParentContacts: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not reorder parent contacts." });
            }
        }

        [HttpGet]
        [Route("children/{childId:int}/escalation-sequence")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetChildEscalationSequence(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var sequence = _familyService.GetChildEscalationSequence(userId, childId);
                return Ok(sequence);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetChildEscalationSequence: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not load child escalation sequence." });
            }
        }

        [HttpGet]
        [Route("children")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetFamilyChildren()
        {
            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var children = _familyService.GetFamilyChildren(userId);
                return Ok(children);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetFamilyChildren: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        // =================================================================
        // SOOTHING MEDIA (MOTHER'S PERSONAL VIDEO & AUDIO)
        // =================================================================

        [HttpPost]
        [Route("children/{childId:int}/soothing-media")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult UploadSoothingMedia(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            var httpRequest = HttpContext.Current?.Request;
            if (httpRequest == null || httpRequest.Files.Count == 0)
                return BadRequest("No video file uploaded.");

            var file = httpRequest.Files[0];
            if (file == null || file.ContentLength == 0)
                return BadRequest("Uploaded file is empty.");

            int? durationSeconds = null;
            if (int.TryParse(httpRequest.Form["durationSeconds"], out int parsedDuration))
            {
                durationSeconds = parsedDuration;
            }

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                byte[] fileBytes;
                using (var ms = new MemoryStream())
                {
                    file.InputStream.CopyTo(ms);
                    fileBytes = ms.ToArray();
                }

                var result = _mediaService.SaveSoothingMedia(
                    childId, userId, file.FileName, file.ContentType, fileBytes, durationSeconds);

                return Ok(result);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.UploadSoothingMedia: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpGet]
        [Route("children/{childId:int}/soothing-media")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetSoothingMedia(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var result = _mediaService.GetSoothingMedia(childId, userId);
                return Ok(result);
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetSoothingMedia: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpGet]
        [Route("children/{childId:int}/soothing-media/stream")]
        [SessionAuthorize(Roles = "Parent")]
        public HttpResponseMessage StreamSoothingMedia(int childId)
        {
            if (childId <= 0)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var mediaInfo = _mediaService.GetMediaFileForStream(childId, userId);

                string path = mediaInfo.Item1;
                string mimeType = mediaInfo.Item2;
                string fileName = mediaInfo.Item3;

                if (!File.Exists(path))
                    return new HttpResponseMessage(HttpStatusCode.NotFound);

                var response = new HttpResponseMessage(HttpStatusCode.OK);
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                response.Content = new StreamContent(stream);
                response.Content.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("inline")
                {
                    FileName = fileName
                };

                return response;
            }
            catch (UnauthorizedAccessException)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            catch (KeyNotFoundException)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.StreamSoothingMedia: {0}", ex);
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        }

        [HttpDelete]
        [Route("children/{childId:int}/soothing-media")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult DeleteSoothingMedia(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                _mediaService.DeleteSoothingMedia(childId, userId);
                return Ok(new { success = true, message = "Soothing media deleted." });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.DeleteSoothingMedia: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        [Route("children/{childId:int}/soothing-media/play")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult TriggerManualSoothingPlayback(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            int userId = ClaimsPrincipalHelper.GetUserId();
            if (userId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                using (var db = new WebApplication2.Models.BabySitterBooking_and_BabyMinderEntities())
                {
                    if (!WebApplication2.Infrastructure.GuardianAccessHelper.ParentCanAccessChild(db, userId, childId))
                        return Content(HttpStatusCode.Forbidden, "You are not authorized to trigger soothing media for this child.");

                    int hasTable = db.Database.SqlQuery<int>(
                        "SELECT CASE WHEN OBJECT_ID('dbo.ManualSoothingPlaybackRequest', 'U') IS NOT NULL THEN 1 ELSE 0 END").FirstOrDefault();
                    if (hasTable == 0)
                        return BadRequest("Manual soothing playback is not enabled on this database schema.");

                    var mediaPath = db.Database.SqlQuery<string>(
                        "SELECT TOP 1 StoragePath FROM dbo.ChildSoothingMedia WHERE Child_ID = @p0 AND IsActive = 1 AND IsDeleted = 0 ORDER BY SoothingMedia_ID DESC",
                        childId).FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(mediaPath) || !System.IO.File.Exists(mediaPath))
                        return Content(HttpStatusCode.NotFound, "No active soothing media recording was found for this child.");

                    int activeDevices = db.Database.SqlQuery<int>(
                        @"SELECT COUNT(1)
                          FROM dbo.MonitoringDeviceSession d
                          JOIN dbo.IndependentMonitoringSession s ON s.IndependentMonitoringSession_ID = d.IndependentMonitoringSession_ID
                          WHERE s.Child_ID = @p0 AND s.Status = 'Active' AND s.IsDeleted = 0
                            AND d.RevokedAtUtc IS NULL AND d.ExpiresAtUtc > GETUTCDATE()",
                        childId).FirstOrDefault();
                    if (activeDevices == 0)
                        return BadRequest("No paired nursery monitoring device is currently active for this child.");

                    // Expire stale pending requests (>10 min)
                    db.Database.ExecuteSqlCommand(
                        "UPDATE dbo.ManualSoothingPlaybackRequest SET Status = 'Expired' WHERE Child_ID = @p0 AND Status = 'Pending' AND CreatedAtUtc < DATEADD(minute, -10, SYSUTCDATETIME()) AND IsDeleted = 0",
                        childId);

                    int reqId = db.Database.SqlQuery<int>(
                        @"INSERT INTO dbo.ManualSoothingPlaybackRequest (Child_ID, RequestedByUserId, Status, CreatedAtUtc, IsDeleted)
                          VALUES (@p0, @p1, 'Pending', SYSUTCDATETIME(), 0);
                          SELECT CAST(SCOPE_IDENTITY() AS INT);",
                        childId, userId).Single();

                    return Ok(new { success = true, requestId = reqId, childId = childId, status = "Pending" });
                }
            }
            catch (System.Data.SqlClient.SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                return Content(HttpStatusCode.Conflict, "A soothing playback request is already pending for this child.");
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.TriggerManualSoothingPlayback: {0}", ex);
                return BadRequest(ex.Message);
            }
        }

        // =================================================================
        // CRY ALERT ESCALATION ENGINE
        // =================================================================

        [HttpPost]
        [Route("children/{childId:int}/test-cry-alert")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult TriggerTestCryAlert(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var state = _escalationService.TriggerTestCryEscalation(childId, userId);
                return Ok(state);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.TriggerTestCryAlert: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not trigger test cry alert." });
            }
        }

        [HttpPost]
        [Route("escalation/{alertId:guid}/advance-test")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult AdvanceTestEscalation(Guid alertId)
        {
            if (alertId == Guid.Empty)
                return BadRequest("Alert ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var state = _escalationService.AdvanceTestEscalation(alertId, userId);
                return Ok(state);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, new { message = ex.Message });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, new { message = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.AdvanceTestEscalation: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, new { message = "Could not advance test escalation." });
            }
        }

        [HttpPost]
        [Route("escalation/trigger")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult TriggerCryEscalation([FromBody] TriggerCryEscalationRequestDto request)
        {
            if (request == null || request.ChildId <= 0)
                return BadRequest("Child ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                Guid alertId = request.AlertId ?? Guid.NewGuid();
                var state = _escalationService.TriggerCryEscalation(request.ChildId, request.JobId, alertId, userId);
                return Ok(state);
            }
            catch (UnauthorizedAccessException)
            {
                return Content(HttpStatusCode.Forbidden, "You are not authorized to trigger escalation for this child.");
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.TriggerCryEscalation: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, "An error occurred while triggering cry escalation.");
            }
        }

        [HttpPost]
        [Route("escalation/{alertId:guid}/acknowledge")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult AcknowledgeEscalation(Guid alertId)
        {
            if (alertId == Guid.Empty)
                return BadRequest("Alert ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var state = _escalationService.AcknowledgeEscalation(alertId, userId);
                return Ok(state);
            }
            catch (UnauthorizedAccessException)
            {
                return Content(HttpStatusCode.Forbidden, "You are not authorized to acknowledge this escalation.");
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.AcknowledgeEscalation: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, "An error occurred while acknowledging the escalation.");
            }
        }

        [HttpPost]
        [Route("escalation/process")]
        [AllowAnonymous]
        public IHttpActionResult ProcessDueEscalations()
        {
            // Secure internal sweeper endpoint — reuse the existing ops sweep key
            // from Web.config (MonitoringOpsSweepKey). Ordinary users cannot
            // trigger escalation processing. The in-process scheduler
            // (FamilyEscalationScheduler) calls CryEscalationService directly
            // and does not use this HTTP endpoint.
            string configuredKey = System.Configuration.ConfigurationManager.AppSettings["MonitoringOpsSweepKey"];
            if (string.IsNullOrWhiteSpace(configuredKey))
            {
                return Content(HttpStatusCode.ServiceUnavailable,
                    "The escalation sweeper is not configured on this server.");
            }

            IEnumerable<string> providedValues;
            string providedKey = Request.Headers.TryGetValues("X-Ops-Sweep-Key", out providedValues)
                ? providedValues.FirstOrDefault()
                : null;

            if (string.IsNullOrEmpty(providedKey) || !FixedTimeEquals(providedKey, configuredKey))
            {
                return Content(HttpStatusCode.Unauthorized,
                    "A valid X-Ops-Sweep-Key header is required.");
            }

            try
            {
                var result = _escalationService.ProcessDueFamilyEscalations();
                return Ok(result);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.ProcessDueEscalations: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, "An error occurred while processing due escalations.");
            }
        }

        [HttpGet]
        [Route("escalation/{alertId:guid}")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetEscalationStatus(Guid alertId)
        {
            if (alertId == Guid.Empty)
                return BadRequest("Alert ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var state = _escalationService.GetEscalationStatus(alertId, userId);
                if (state == null)
                    return NotFound();

                return Ok(state);
            }
            catch (UnauthorizedAccessException)
            {
                return Content(HttpStatusCode.Forbidden, "You are not authorized to view this escalation.");
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetEscalationStatus: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, "An error occurred while retrieving escalation status.");
            }
        }

        [HttpGet]
        [Route("children/{childId:int}/active-escalation")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetActiveEscalationForChild(int childId)
        {
            if (childId <= 0)
                return BadRequest("Child ID must be positive.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var state = _escalationService.GetActiveEscalationForChild(childId, userId);
                if (state == null)
                    return NotFound();

                return Ok(state);
            }
            catch (UnauthorizedAccessException)
            {
                return Content(HttpStatusCode.Forbidden, "You are not authorized to view active escalations for this child.");
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetActiveEscalationForChild: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, "An error occurred while retrieving the active escalation.");
            }
        }

        [HttpGet]
        [Route("escalation/{alertId:guid}/history")]
        [SessionAuthorize(Roles = "Parent")]
        public IHttpActionResult GetEscalationHistory(Guid alertId)
        {
            if (alertId == Guid.Empty)
                return BadRequest("Alert ID is required.");

            try
            {
                int userId = ClaimsPrincipalHelper.GetUserId();
                var history = _escalationService.GetEscalationHistory(alertId, userId);
                if (history == null)
                    return NotFound();

                return Ok(history);
            }
            catch (UnauthorizedAccessException)
            {
                return Content(HttpStatusCode.Forbidden, "You are not authorized to view escalation history.");
            }
            catch (KeyNotFoundException)
            {
                return NotFound();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                Trace.TraceError("FamilyController.GetEscalationHistory: {0}", ex);
                return Content(HttpStatusCode.InternalServerError, "An error occurred while retrieving escalation history.");
            }
        }

        private static bool FixedTimeEquals(string left, string right)
        {
            byte[] a = System.Text.Encoding.UTF8.GetBytes(left ?? string.Empty);
            byte[] b = System.Text.Encoding.UTF8.GetBytes(right ?? string.Empty);
            int diff = a.Length ^ b.Length;
            for (int i = 0; i < a.Length && i < b.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
