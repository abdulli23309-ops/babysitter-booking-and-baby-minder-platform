using System;
using System.Collections.Generic;
using System.Net;
using System.Web.Http;
using WebApplication2.DTOs;
using WebApplication2.Infrastructure;
using WebApplication2.Services.Implementations;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Controllers
{
    /// <summary>
    /// CRUD for durable weekly recurring-availability rules (dbo.SitterRecurringRule).
    ///
    /// SECURITY: Every public method derives the sitter ID from the authenticated
    /// principal (ClaimsPrincipalHelper.GetUserId()). A client-supplied SitterId in
    /// the request body is NEVER used for ownership decisions — it is validated for
    /// mismatch (403) and then discarded. Persistence always uses the authenticated id.
    ///
    /// Feature flag EnableRecurringRules is enforced in the service layer FIRST;
    /// the controller does not need to check it separately.
    /// </summary>
    [RoutePrefix("api/recurring-rules")]
    [SessionAuthorize(Roles = "Sitter")]
    public class RecurringRuleController : ApiController
    {
        private readonly IRecurringRuleService _service;

        public RecurringRuleController() : this(new RecurringRuleService())
        {
        }

        public RecurringRuleController(IRecurringRuleService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        /// <summary>
        /// Create a new recurring rule for the authenticated sitter.
        /// POST api/recurring-rules/create
        /// </summary>
        [HttpPost]
        [Route("create")]
        public IHttpActionResult Create([FromBody] RecurringRuleRequestDto dto)
        {
            if (dto == null)
                return BadRequest("Rule data is required.");

            int authenticatedSitterId = ClaimsPrincipalHelper.GetUserId();
            if (authenticatedSitterId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            if (dto.SitterId != authenticatedSitterId)
                return Content(HttpStatusCode.Forbidden,
                    "Access denied: you may only create rules for your own sitter profile.");

            try
            {
                var rule = _service.Create(dto, authenticatedSitterId);
                return Ok(rule);
            }
            catch (RecurringRuleConflictException ex)
            {
                // Exact duplicate: the request is valid but conflicts with an
                // existing live rule. 409, not 400.
                return Content(HttpStatusCode.Conflict, new
                {
                    error = "duplicate_schedule",
                    message = ex.Message,
                    conflictingRuleId = ex.ConflictingRuleId
                });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>
        /// List all non-deleted recurring rules for the authenticated sitter.
        /// GET api/recurring-rules
        /// </summary>
        [HttpGet]
        [Route("")]
        public IHttpActionResult GetRules()
        {
            int authenticatedSitterId = ClaimsPrincipalHelper.GetUserId();
            if (authenticatedSitterId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                var rules = _service.GetRules(authenticatedSitterId);
                return Ok(rules);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>
        /// Get a single recurring rule by ID, only if owned by the authenticated sitter.
        /// GET api/recurring-rules/{ruleId}
        /// </summary>
        [HttpGet]
        [Route("{ruleId:int}")]
        public IHttpActionResult GetRule(int ruleId)
        {
            if (ruleId <= 0)
                return BadRequest("Rule ID must be a positive integer.");

            int authenticatedSitterId = ClaimsPrincipalHelper.GetUserId();
            if (authenticatedSitterId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                var rule = _service.GetRule(ruleId, authenticatedSitterId);
                return Ok(rule);
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        /// <summary>
        /// Update an existing recurring rule, only if owned by the authenticated sitter.
        /// PUT api/recurring-rules/{ruleId}
        /// </summary>
        [HttpPut]
        [Route("{ruleId:int}")]
        public IHttpActionResult Update(int ruleId, [FromBody] RecurringRuleRequestDto dto)
        {
            if (ruleId <= 0)
                return BadRequest("Rule ID must be a positive integer.");
            if (dto == null)
                return BadRequest("Rule data is required.");

            int authenticatedSitterId = ClaimsPrincipalHelper.GetUserId();
            if (authenticatedSitterId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            if (dto.SitterId != authenticatedSitterId)
                return Content(HttpStatusCode.Forbidden,
                    "Access denied: you may only update rules for your own sitter profile.");

            try
            {
                var rule = _service.Update(ruleId, dto, authenticatedSitterId);
                return Ok(rule);
            }
            catch (RecurringRuleConflictException ex)
            {
                // The update would move this rule onto an exact duplicate key.
                return Content(HttpStatusCode.Conflict, new
                {
                    error = "duplicate_schedule",
                    message = ex.Message,
                    conflictingRuleId = ex.ConflictingRuleId
                });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Content(HttpStatusCode.Forbidden, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        [HttpPost]
        [Route("{ruleId:int}/active")]
        public IHttpActionResult SetActive(int ruleId, [FromBody] SetRuleActiveDto dto)
        {
            if (ruleId <= 0)
                return BadRequest("Rule ID must be a positive integer.");
            if (dto == null)
                return BadRequest("IsActive flag is required.");

            int authenticatedSitterId = ClaimsPrincipalHelper.GetUserId();
            if (authenticatedSitterId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                var rule = _service.SetActive(ruleId, dto.IsActive, authenticatedSitterId);
                return Ok(rule);
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        public class SetRuleActiveDto
        {
            public bool IsActive { get; set; }
        }

        /// <summary>
        /// Soft-delete a recurring rule (IsDeleted = 1), only if owned by the authenticated sitter.
        /// DELETE api/recurring-rules/{ruleId}
        /// </summary>
        [HttpDelete]
        [Route("{ruleId:int}")]
        public IHttpActionResult Delete(int ruleId)
        {
            if (ruleId <= 0)
                return BadRequest("Rule ID must be a positive integer.");

            int authenticatedSitterId = ClaimsPrincipalHelper.GetUserId();
            if (authenticatedSitterId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                _service.Delete(ruleId, authenticatedSitterId);

                return Ok(new { message = "Rule deleted." });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _service is IDisposable disposable)
            {
                disposable.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}