using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Web;
using System.Web.Hosting;
using System.Web.Http;
using WebApplication2.Infrastructure;
using WebApplication2.Models;

namespace WebApplication2.Controllers
{
    /// <summary>
    /// Thin role-authorized controller exposing the final additive FYP workflows:
    /// CAN-003/004/005 (cancellation compensation quote/ledger),
    /// ERN-003 (simulated cancellation compensation earnings line),
    /// SUB-001/002 (trusted substitutes & parent approval),
    /// AVL-007 (urgent day-off requests),
    /// MON-005 (one-tap reassurance),
    /// ALT-002 (parent alert opt-out preferences),
    /// FYP-004 (parent-to-sitter active-job instructions),
    /// TSK-003 (task-specific video evidence upload/list/download),
    /// PAR-014 (public sitter share links),
    /// CRY-009 (cry-triggered video call invitation state machine).
    /// </summary>
    [RoutePrefix("api/lc")]
    public class CompletionFeaturesController : ApiController
    {
        // ── CAN-003 / CAN-004 / CAN-005 ──
        [HttpPost]
        [SessionAuthorize]
        [Route("cancellation/quote")]
        public IHttpActionResult QuoteCancellation([FromBody] CancelQuoteRequest dto)
        {
            if (dto == null) return BadRequest("Request body is required.");
            try
            {
                var quote = CancellationPolicyHelper.Calculate(
                    dto.JobId, dto.CancelledByRole, dto.BaseAmountPkr,
                    dto.Timing ?? "BeforeStart", dto.IsEmergencyOrIllness, dto.OverrideRate);
                return Ok(quote);
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
        }

        // ── ERN-003: Simulated cancellation compensation earnings line ──
        [HttpGet]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("earnings/cancellation-compensation")]
        public IHttpActionResult GetCancellationCompensationEarnings()
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
                return Ok(CompletionFeaturesHelper.GetCancellationCompensationEarnings(db, userId));
        }

        // ── SUB-001 / SUB-002 ──
        [HttpGet]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("substitutes")]
        public IHttpActionResult GetSubstitutes()
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
                return Ok(new { substitutes = CompletionFeaturesHelper.GetSubstitutes(db, userId) });
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("substitutes")]
        public IHttpActionResult AddSubstitute([FromBody] AddSubstituteRequest dto)
        {
            if (dto == null || dto.SubstituteSitterId <= 0) return BadRequest("Valid substituteSitterId is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.AddSubstitute(db, userId, dto.SubstituteSitterId, dto.RelationshipLabel));
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("substitutes/request")]
        public IHttpActionResult RequestSubstitution([FromBody] SubRequestBody dto)
        {
            if (dto == null || dto.JobId <= 0 || dto.SubstituteSitterId <= 0)
                return BadRequest("Valid jobId and substituteSitterId are required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.CreateSubstitutionRequest(db, userId, dto.JobId, dto.SubstituteSitterId, dto.Reason));
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
            catch (InvalidOperationException ex) { return Content(HttpStatusCode.Conflict, ex.Message); }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Parent")]
        [Route("substitutes/{requestId:int}/decide")]
        public IHttpActionResult DecideSubstitution(int requestId, [FromBody] DecisionBody dto)
        {
            if (dto == null) return BadRequest("Request body is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.DecideSubstitution(db, userId, requestId, dto.Approve, dto.Note));
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
            catch (InvalidOperationException ex) { return Content(HttpStatusCode.Conflict, ex.Message); }
        }

        // ── AVL-007 ──
        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("urgent-day-off")]
        public IHttpActionResult CreateUrgentDayOff([FromBody] UrgentDayOffBody dto)
        {
            if (dto == null || dto.JobId <= 0 || !SitterDayOffHelper.TryParseDateOnly(dto.OffDate, out var offDate))
                return BadRequest("Valid jobId and offDate (yyyy-MM-dd) are required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.CreateUrgentDayOff(db, userId, dto.JobId, offDate, dto.Reason));
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        // ── MON-005 ──
        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("reassurance")]
        public IHttpActionResult SendReassurance([FromBody] ReassuranceBody dto)
        {
            if (dto == null || dto.JobId <= 0) return BadRequest("Valid jobId is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.SendQuickReassurance(db, userId, dto.JobId, dto.ChildId, dto.MessageText, dto.ClientMessageKey));
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [SessionAuthorize]
        [Route("reassurance/{jobId:int}")]
        public IHttpActionResult GetReassurance(int jobId)
        {
            if (jobId <= 0) return BadRequest("Valid jobId is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            string role = ClaimsPrincipalHelper.GetRole();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(new { messages = CompletionFeaturesHelper.GetQuickReassuranceForJob(db, userId, role, jobId) });
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        // ── ALT-002 ──
        [HttpGet]
        [SessionAuthorize(Roles = "Parent")]
        [Route("alert-preferences")]
        public IHttpActionResult GetAlertPrefs()
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
                return Ok(CompletionFeaturesHelper.GetAlertPreference(db, userId));
        }

        [HttpPut]
        [SessionAuthorize(Roles = "Parent")]
        [Route("alert-preferences")]
        public IHttpActionResult SaveAlertPrefs([FromBody] AlertPrefBody dto)
        {
            if (dto == null) return BadRequest("Request body is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
                return Ok(CompletionFeaturesHelper.SaveAlertPreference(db, userId, dto.ReceivePrimaryAlerts, dto.EmergencyOnlyMode));
        }

        // ── FYP-004 ──
        [HttpPost]
        [SessionAuthorize(Roles = "Parent")]
        [Route("instructions")]
        public IHttpActionResult AddInstruction([FromBody] InstructionBody dto)
        {
            if (dto == null || dto.JobId <= 0) return BadRequest("Valid jobId is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.AddInstruction(db, userId, dto.JobId, dto.ChildId, dto.InstructionText));
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [SessionAuthorize]
        [Route("instructions/{jobId:int}")]
        public IHttpActionResult GetInstructions(int jobId)
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            string role = ClaimsPrincipalHelper.GetRole();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(new { instructions = CompletionFeaturesHelper.GetInstructions(db, userId, role, jobId) });
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        // ── TSK-003: Task-specific video evidence (separate from FeedingRecordings) ──
        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("task-evidence")]
        public IHttpActionResult UploadTaskEvidence()
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            var req = HttpContext.Current?.Request;
            if (req == null || req.Files.Count == 0)
                return BadRequest("A video file is required.");

            if (!int.TryParse(req.Form["jobId"], out int jobId) || jobId <= 0)
                return BadRequest("A valid jobId is required.");
            string taskKey = req.Form["taskKey"];
            int? childId = int.TryParse(req.Form["childId"], out int parsedChild) && parsedChild > 0 ? parsedChild : (int?)null;
            string clientKey = req.Form["clientUploadKey"];

            var file = req.Files[0];
            if (file.ContentLength <= 0 || file.ContentLength > 50L * 1024L * 1024L)
                return BadRequest("File size must be between 1 byte and 50 MB.");

            string ext = Path.GetExtension(file.FileName)?.ToLowerInvariant();
            if (ext != ".mp4" && ext != ".webm" && ext != ".mov")
                return BadRequest("Only .mp4, .webm, and .mov video files are allowed.");

            string mime = ext == ".webm" ? "video/webm" : ext == ".mov" ? "video/quicktime" : "video/mp4";
            string fileName = Guid.NewGuid().ToString("N") + ext;
            string relPath = "TaskEvidence/" + fileName;
            string folder = HostingEnvironment.MapPath("~/App_Data/TaskEvidence");
            Directory.CreateDirectory(folder);
            string fullPath = Path.Combine(folder, fileName);

            try
            {
                file.SaveAs(fullPath);
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var dto = CompletionFeaturesHelper.RecordTaskEvidence(db, userId, jobId, taskKey, childId, relPath, mime, file.ContentLength, clientKey);
                    return Ok(dto);
                }
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [SessionAuthorize]
        [Route("task-evidence/{jobId:int}")]
        public IHttpActionResult ListTaskEvidence(int jobId)
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            string role = ClaimsPrincipalHelper.GetRole();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(new { evidence = CompletionFeaturesHelper.GetTaskEvidenceForJob(db, userId, role, jobId) });
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [SessionAuthorize]
        [Route("task-evidence/file/{evidenceId:int}")]
        public HttpResponseMessage DownloadTaskEvidence(int evidenceId)
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            string role = ClaimsPrincipalHelper.GetRole();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var ev = CompletionFeaturesHelper.GetTaskEvidenceById(db, userId, role, evidenceId);
                    if (ev == null) return new HttpResponseMessage(HttpStatusCode.NotFound);

                    string fileName = Path.GetFileName(ev.RelativeFilePath);
                    string fullPath = Path.Combine(HostingEnvironment.MapPath("~/App_Data/TaskEvidence"), fileName);
                    if (!File.Exists(fullPath)) return new HttpResponseMessage(HttpStatusCode.NotFound);

                    var resp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(File.OpenRead(fullPath))
                    };
                    resp.Content.Headers.ContentType = new MediaTypeHeaderValue(ev.MimeType);
                    return resp;
                }
            }
            catch (UnauthorizedAccessException)
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
        }

        // ── TSK-003 (Nursery Device Recording): mirrors FeedingRecording device boundary ──
        private sealed class DeviceAuthRow
        {
            public int DeviceSessionId { get; set; }
            public int ChildId { get; set; }
        }

        private DeviceAuthRow AuthorizeMonitorDevice(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (Request.Headers.Authorization != null) return null;
            if (!Request.Headers.TryGetValues("X-Monitor-Device", out var values)) return null;
            string token = values.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(token) || token.Length != 64) return null;
            string hash;
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(token))).Replace("-", string.Empty).ToLowerInvariant();
            return db.Database.SqlQuery<DeviceAuthRow>(
                @"SELECT TOP 1 d.MonitoringDeviceSession_ID AS DeviceSessionId, s.Child_ID AS ChildId
                  FROM dbo.MonitoringDeviceSession d
                  INNER JOIN dbo.IndependentMonitoringSession s ON s.IndependentMonitoringSession_ID = d.IndependentMonitoringSession_ID
                  WHERE d.CredentialHash = @p0 AND d.RevokedAtUtc IS NULL AND d.ExpiresAtUtc > GETUTCDATE()
                    AND s.Status = N'Active' AND s.IsDeleted = 0",
                hash).FirstOrDefault();
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("task-evidence/request")]
        public IHttpActionResult RequestNurseryTaskEvidence([FromBody] TaskEvidenceRequestBody dto)
        {
            if (dto == null || dto.JobId <= 0) return BadRequest("Valid jobId is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.CreateTaskEvidenceRequest(db, userId, dto.JobId, dto.ChildId, dto.TaskKey));
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
            catch (InvalidOperationException ex) { return Content(HttpStatusCode.Conflict, new { message = ex.Message }); }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("task-evidence/request/{publicId:guid}/stop")]
        public IHttpActionResult StopNurseryTaskEvidence(Guid publicId)
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.StopTaskEvidenceRequest(db, userId, publicId));
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [SessionAuthorize]
        [Route("task-evidence/requests/{jobId:int}")]
        public IHttpActionResult ListNurseryTaskEvidenceRequests(int jobId)
        {
            if (jobId <= 0) return BadRequest("Valid jobId is required.");
            int userId = ClaimsPrincipalHelper.GetUserId();
            string role = ClaimsPrincipalHelper.GetRole();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(new { requests = CompletionFeaturesHelper.GetTaskEvidenceRequestsForJob(db, userId, role, jobId) });
            }
            catch (UnauthorizedAccessException ex) { return Content(HttpStatusCode.Forbidden, ex.Message); }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [Route("device/task-evidence/pending")]
        public IHttpActionResult DeviceClaimPendingTaskEvidence()
        {
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                var dev = AuthorizeMonitorDevice(db);
                if (dev == null) return Content(HttpStatusCode.Unauthorized, "Invalid device credential.");
                return Ok(CompletionFeaturesHelper.ClaimPendingTaskEvidenceForDevice(db, dev.ChildId));
            }
        }

        [HttpGet]
        [Route("device/task-evidence/{publicId:guid}/status")]
        public IHttpActionResult DeviceGetTaskEvidenceStatus(Guid publicId)
        {
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                var dev = AuthorizeMonitorDevice(db);
                if (dev == null) return Content(HttpStatusCode.Unauthorized, "Invalid device credential.");
                string status = CompletionFeaturesHelper.GetTaskEvidenceRequestStatusForDevice(db, dev.ChildId, publicId);
                return Ok(new { status });
            }
        }

        [HttpPost]
        [Route("device/task-evidence/upload")]
        public IHttpActionResult DeviceUploadTaskEvidence()
        {
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                var dev = AuthorizeMonitorDevice(db);
                if (dev == null) return Content(HttpStatusCode.Unauthorized, "Invalid device credential.");

                var req = HttpContext.Current?.Request;
                if (req == null || req.Files.Count == 0)
                    return BadRequest("A video file is required.");
                if (!Guid.TryParse(req.Form["publicId"] ?? req.Form["id"], out Guid publicId))
                    return BadRequest("Valid publicId is required.");

                int? durationSeconds = int.TryParse(req.Form["durationSeconds"], out int dur) && dur > 0 ? dur : (int?)null;
                var file = req.Files[0];
                if (file.ContentLength <= 0 || file.ContentLength > 50L * 1024L * 1024L)
                    return BadRequest("File size must be between 1 byte and 50 MB.");

                string ext = Path.GetExtension(file.FileName)?.ToLowerInvariant();
                if (ext != ".mp4" && ext != ".webm" && ext != ".mov")
                    ext = ".webm";
                string mime = ext == ".mp4" ? "video/mp4" : ext == ".mov" ? "video/quicktime" : "video/webm";
                string fileName = Guid.NewGuid().ToString("N") + ext;
                string relPath = "TaskEvidence/" + fileName;
                string folder = HostingEnvironment.MapPath("~/App_Data/TaskEvidence");
                Directory.CreateDirectory(folder);
                string fullPath = Path.Combine(folder, fileName);

                try
                {
                    file.SaveAs(fullPath);
                    return Ok(CompletionFeaturesHelper.CompleteTaskEvidenceFromDevice(db, dev.ChildId, publicId, relPath, mime, file.ContentLength, durationSeconds));
                }
                catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
                catch (Exception ex)
                {
                    CompletionFeaturesHelper.FailTaskEvidenceFromDevice(db, dev.ChildId, publicId, ex.Message);
                    return BadRequest("Could not save task evidence recording.");
                }
            }
        }

        [HttpPost]
        [Route("device/task-evidence/fail")]
        public IHttpActionResult DeviceFailTaskEvidence([FromBody] TaskEvidenceFailBody dto)
        {
            if (dto == null || dto.PublicId == Guid.Empty) return BadRequest("Valid publicId is required.");
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                var dev = AuthorizeMonitorDevice(db);
                if (dev == null) return Content(HttpStatusCode.Unauthorized, "Invalid device credential.");
                CompletionFeaturesHelper.FailTaskEvidenceFromDevice(db, dev.ChildId, dto.PublicId, dto.Reason);
                return Ok(new { ok = true });
            }
        }

        public class TaskEvidenceRequestBody { public int JobId { get; set; } public int? ChildId { get; set; } public string TaskKey { get; set; } }
        public class TaskEvidenceFailBody { public Guid PublicId { get; set; } public string Reason { get; set; } }

        // ── PAR-014 ──
        [HttpPost]
        [SessionAuthorize(Roles = "Parent")]
        [Route("share-sitter/{sitterId:int}")]
        public IHttpActionResult CreateShareLink(int sitterId)
        {
            int userId = ClaimsPrincipalHelper.GetUserId();
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.CreateShareLink(db, userId, sitterId));
            }
            catch (KeyNotFoundException ex) { return Content(HttpStatusCode.NotFound, ex.Message); }
        }

        [HttpGet]
        [AllowAnonymous]
        [Route("shared-sitter/{token}")]
        public IHttpActionResult ResolveShareLink(string token)
        {
            using (var db = new BabySitterBooking_and_BabyMinderEntities())
            {
                var profile = CompletionFeaturesHelper.ResolveShareLink(db, token);
                if (profile == null) return Content(HttpStatusCode.NotFound, "Share link is invalid or expired.");
                return Ok(profile);
            }
        }

        // ── CRY-009 ──
        [HttpPost]
        [SessionAuthorize]
        [Route("cry-call")]
        public IHttpActionResult UpsertCryCall([FromBody] CryCallBody dto)
        {
            if (dto == null || dto.TargetParentId <= 0) return BadRequest("Valid targetParentId and incidentKey are required.");
            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                    return Ok(CompletionFeaturesHelper.UpsertCallInvitation(db, dto.IncidentKey, dto.JobId, dto.ChildId, dto.TargetParentId, dto.MiroTalkRoomId, dto.State));
            }
            catch (ArgumentException ex) { return BadRequest(ex.Message); }
        }

        public class CancelQuoteRequest { public int JobId { get; set; } public string CancelledByRole { get; set; } public decimal BaseAmountPkr { get; set; } public string Timing { get; set; } public bool IsEmergencyOrIllness { get; set; } public decimal? OverrideRate { get; set; } }
        public class AddSubstituteRequest { public int SubstituteSitterId { get; set; } public string RelationshipLabel { get; set; } }
        public class SubRequestBody { public int JobId { get; set; } public int SubstituteSitterId { get; set; } public string Reason { get; set; } }
        public class DecisionBody { public bool Approve { get; set; } public string Note { get; set; } }
        public class UrgentDayOffBody { public int JobId { get; set; } public string OffDate { get; set; } public string Reason { get; set; } }
        public class ReassuranceBody { public int JobId { get; set; } public int? ChildId { get; set; } public string MessageText { get; set; } public string ClientMessageKey { get; set; } }
        public class AlertPrefBody { public bool ReceivePrimaryAlerts { get; set; } public bool EmergencyOnlyMode { get; set; } }
        public class InstructionBody { public int JobId { get; set; } public int? ChildId { get; set; } public string InstructionText { get; set; } }
        public class CryCallBody { public string IncidentKey { get; set; } public int? JobId { get; set; } public int? ChildId { get; set; } public int TargetParentId { get; set; } public string MiroTalkRoomId { get; set; } public string State { get; set; } }
    }
}
