using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Web;
using System.Web.Http;
using System.Web.Http.Cors;
using WebApplication2.DTOs;
using WebApplication2.Enums;
using WebApplication2.Infrastructure;
using WebApplication2.Models;
using WebApplication2.Services.Implementations;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Controllers
{
    [RoutePrefix("api/babysitter")]
    // CORS (Phase 1 Fix C): intentionally NO per-controller [EnableCors] here.
    // A per-controller attribute would override the single global config-driven
    // policy in WebApiConfig.Register (Web.config key "AllowedCorsOrigins") —
    // that is exactly how wildcard ("*","*","*") CORS survived before Phase 1.
    [SessionAuthorize(Roles = "Sitter")] // B5: sitter-exclusive controller; login/register are [AllowAnonymous] below
    public class BabysitterController : ApiController
    {
        private readonly IAccountService _accountService;

        public BabysitterController() : this(new AccountService())
        {
        }

        public BabysitterController(IAccountService accountService)
        {
            _accountService = accountService ?? throw new ArgumentNullException(nameof(accountService));
        }
        // ---------------- REGISTER (multipart, stores filename only) ----------------
        [HttpPost]
        [AllowAnonymous] // B5: registration remains public
        [Route("register")]
        public IHttpActionResult RegisterBabysitter()
        {
            try
            {
                var httpRequest = HttpContext.Current.Request;

                string fullName = httpRequest.Form["FullName"];
                string email = httpRequest.Form["EmailAddress"];
                string username = httpRequest.Form["Username"];
                string password = httpRequest.Form["Password"];
                string phone = httpRequest.Form["PhoneNumber"];
                string dobStr = httpRequest.Form["DOB"];
                string expStr = httpRequest.Form["ExperienceYears"];
                string rateStr = httpRequest.Form["HourlyRate"];
                bool useDefault = httpRequest.Form["UseDefaultPicture"] == "true";

                if (string.IsNullOrWhiteSpace(fullName) ||
                    string.IsNullOrWhiteSpace(email) ||
                    string.IsNullOrWhiteSpace(username) ||
                    string.IsNullOrWhiteSpace(password))
                    return BadRequest("FullName, Email, Username and Password are required.");

                var emailErr = ValidationHelper.ValidateEmail(email);
                if (emailErr != null) return BadRequest("Email format is invalid.");

                var passErr = ValidationHelper.ValidatePassword(password);
                if (passErr != null) return BadRequest("Password must not exceed 256 characters.");

                DateTime dob;
                if (!DateTime.TryParse(dobStr, out dob))
                    dob = new DateTime(2000, 1, 1);

                int exp = int.TryParse(expStr, out int e) ? e : 0;
                // HourlyRate is optional at signup: absent/empty => NULL, and the
                // sitter sets their real rate later via /set-availability.
                decimal? rate = null;
                if (!string.IsNullOrWhiteSpace(rateStr))
                {
                    if (!decimal.TryParse(rateStr, out decimal r))
                        return BadRequest("HourlyRate must be a valid number.");
                    if (r < 0) return BadRequest("HourlyRate cannot be negative.");
                    rate = r;
                }
                if (exp < 0) return BadRequest("ExperienceYears cannot be negative.");

                int? prefMinChildAge = null;
                int? prefMaxChildAge = null;
                string minChildAgeStr = httpRequest.Form["PreferredChildMinAgeYears"];
                string maxChildAgeStr = httpRequest.Form["PreferredChildMaxAgeYears"];
                string prefChildGender = httpRequest.Form["PreferredChildGender"];
                if (!string.IsNullOrWhiteSpace(minChildAgeStr))
                {
                    if (!int.TryParse(minChildAgeStr, out int minVal))
                        return BadRequest("PreferredChildMinAgeYears must be a valid integer.");
                    prefMinChildAge = minVal;
                }
                if (!string.IsNullOrWhiteSpace(maxChildAgeStr))
                {
                    if (!int.TryParse(maxChildAgeStr, out int maxVal))
                        return BadRequest("PreferredChildMaxAgeYears must be a valid integer.");
                    prefMaxChildAge = maxVal;
                }
                ChildEligibilityHelper.ValidateChildPreferences(prefMinChildAge, prefMaxChildAge, prefChildGender, out _);

                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    if (db.Babysitters.Any(b => b.EmailAddress == email || b.Username == username))
                        return BadRequest("A user with this Email or Username already exists.");

                    // Handle image (null when no photo uploaded)
                    string fileName = null;
                    if (!useDefault && httpRequest.Files.Count > 0)
                    {
                        var postedFile = httpRequest.Files[0];
                        if (postedFile != null && postedFile.ContentLength > 0)
                        {
                            string ext = Path.GetExtension(postedFile.FileName).ToLower();
                            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png")
                                return BadRequest("Only JPG/PNG images are allowed.");

                            fileName = Guid.NewGuid().ToString() + ext;
                            string folderPath = HttpContext.Current.Server.MapPath("~/Images/Sitters/");
                            if (!Directory.Exists(folderPath))
                                Directory.CreateDirectory(folderPath);

                            string fullPath = Path.Combine(folderPath, fileName);
                            postedFile.SaveAs(fullPath);
                        }
                    }

                    var sitter = new Babysitter
                    {
                        FullName = fullName,
                        EmailAddress = email,
                        Username = username,
                        Password = PasswordHasher.HashPassword(password), // B4: hashed at rest
                        PhoneNumber = phone,
                        DOB = dob,
                        ExperienceYears = exp,
                        HourlyRate = rate,
                        PictureAddress = fileName != null ? "Sitters/" + fileName : null,
                        AvailabilityStatus = "Available",
                        CreatedAt = DateTime.Now
                    };

                    db.Babysitters.Add(sitter);
                    db.SaveChanges();

                    string gender = httpRequest.Form["Gender"];
                    if (!string.IsNullOrWhiteSpace(gender))
                    {
                        SitterEligibilityHelper.SetSitterGender(db, sitter.Sitter_ID, gender);
                    }

                    if (prefMinChildAge.HasValue || prefMaxChildAge.HasValue || !string.IsNullOrWhiteSpace(prefChildGender))
                    {
                        ChildEligibilityHelper.SetSitterChildPreferences(
                            db, sitter.Sitter_ID, prefMinChildAge, prefMaxChildAge, prefChildGender);
                    }

                    return Ok(new { message = "Sitter Registered Successfully" });
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Registration Error: " + ex.Message);
            }
        }
        [HttpGet]
        [Route("earnings/{sitterId}")]
        public IHttpActionResult GetEarnings(int sitterId)
        {
            if (sitterId <= 0)
                return BadRequest("Sitter ID must be a positive integer.");

            // B5 IDOR: a Sitter may only view their own earnings.
            if (ClaimsPrincipalHelper.GetRole() != UserRole.Sitter.ToDisplayString() || ClaimsPrincipalHelper.GetUserId() != sitterId)
                return Content(HttpStatusCode.Forbidden, "Access denied: you may only view your own earnings.");

            try
            {
                var result = _accountService.GetSitterEarnings(sitterId);
                return Ok(result);
            }
            catch (Exception ex)
            {
                return BadRequest("Error: " + ex.Message);
            }
        }

        [HttpGet]
        [Route("earnings/{sitterId}/transactions")]
        public IHttpActionResult GetEarningsTransactions(int sitterId)
        {
            if (sitterId <= 0)
                return BadRequest("Sitter ID must be a positive integer.");

            if (ClaimsPrincipalHelper.GetRole() != UserRole.Sitter.ToDisplayString() || ClaimsPrincipalHelper.GetUserId() != sitterId)
                return Content(HttpStatusCode.Forbidden, "Access denied: you may only view your own payment ledger.");

            try
            {
                using (var db = new WebApplication2.Models.BabySitterBooking_and_BabyMinderEntities())
                {
                    return Ok(PaymentLedgerHelper.GetSitterTransactions(db, sitterId));
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Error: " + ex.Message);
            }
        }

        // ---------------- LOGIN (unchanged from ParentController pattern) ----------------
        [HttpPost]
        [AllowAnonymous] // B5: login remains public
        [Route("login")]
        public IHttpActionResult LoginBabysitter(WebApplication2.DTOs.LoginDTO login)
        {
            // B7: Null body guard
            if (login == null)
                return BadRequest("Login details are required.");

            // B7: Validate input using centralized helper
            var inputValidation = ValidationHelper.ValidateLoginInput(login.Username, login.Password, login.Role, UserRole.Sitter.ToDisplayString());
            if (!inputValidation.IsValid)
                return BadRequest(inputValidation.ErrorMessage);

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var sitter = db.Babysitters.FirstOrDefault(s => s.Username == login.Username);

                    if (sitter == null)
                        return Content(HttpStatusCode.Unauthorized, "User not found");

                    // B6: Reject soft-deleted accounts at login.
                    if (sitter.IsDeleted)
                        return Content(HttpStatusCode.Unauthorized, "Account has been deactivated.");

                    // B4: BCrypt-first password verification with legacy SHA256/plaintext fallback
                    var verifyResult = PasswordHasher.VerifyPassword(login.Password ?? string.Empty, sitter.Password);
                    if (!verifyResult.IsValid)
                        return Content(HttpStatusCode.Unauthorized, "Wrong password");

                    if (verifyResult.NeedsUpgrade)
                    {
                        string newHash = PasswordHasher.HashPassword(login.Password ?? string.Empty);
                        PasswordHasher.UpgradePassword(db, sitter.Sitter_ID, UserRole.Sitter.ToDisplayString(), newHash);
                    }

                    // Issue an opaque session token backed by the UserSessions table.
                    var token = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                    var sessionCreated = DateTime.UtcNow;
                    // SESSION EXPIRY (Phase 1 Fix F): lifetime comes from the
                    // configured SessionExpiryDays (Web.config appSettings) via
                    // Infrastructure/SessionSettings.cs — do NOT hardcode a number
                    // here. This is the sitter-role login endpoint; the unified
                    // login lives in AuthController.Login and uses the same source.
                    int sessionExpiryDays = SessionSettings.GetSessionExpiryDays();
                    var sessionExpires = sessionCreated.AddDays(sessionExpiryDays);
                    db.Database.ExecuteSqlCommand(
                        "INSERT INTO UserSessions (Token, UserId, Role, CreatedAt, ExpiresAt) VALUES (@p0, @p1, @p2, @p3, @p4)",
                        token, sitter.Sitter_ID, UserRole.Sitter.ToDisplayString(), sessionCreated, sessionExpires);

                    return Ok(new
                    {
                        message = "Login Successful",
                        userId = sitter.Sitter_ID,
                        name = sitter.FullName,
                        role = UserRole.Sitter.ToDisplayString(),
                        token = token,
                        expiresAt = sessionExpires.ToString("o")
                        // you can add more fields if needed (e.g., hourly rate)
                    });
                }
            }
            catch (Exception ex)
            {
                // SECURITY (Phase 1 Fix B): never echo exception details to the
                // client — they can contain SQL text, table/column names or
                // connection details. Full details go to the server trace log.
                System.Diagnostics.Trace.TraceError("BabySitterController.Login failed: {0}", ex);
                return BadRequest("Login failed. Please try again.");
            }
        }

        [HttpPost]
        [HttpDelete]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("deactivate/{id:int?}")]
        public IHttpActionResult DeactivateSitterAccount(int? id = null)
        {
            if (id.HasValue && id.Value <= 0)
                return BadRequest("Sitter ID must be a positive integer.");

            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            // B6 IDOR: cross-account deactivation is strictly forbidden
            if (id.HasValue && id.Value != currentUserId)
                return Content(HttpStatusCode.Forbidden, "Access denied: you may only deactivate your own account.");

            try
            {
                _accountService.DeactivateSitter(currentUserId);
                return Ok(new { message = "Account deactivated successfully. All sessions revoked." });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Deactivation Error: " + ex.Message);
            }
        }

        // ---------------- ADDITIVE: SITTER SELF-UPDATE ----------------
        // PUT api/babysitter/update/{sitterId}
        // Allows a sitter to update their OWN existing profile columns. Additive only:
        // no existing route is changed. Password / IsDeleted / Sitter_ID are not editable here.
        [HttpPut]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("update/{sitterId}")]
        public IHttpActionResult UpdateSitter(int sitterId, [FromBody] UpdateSitterDto dto)
        {
            if (sitterId <= 0)
                return BadRequest("Sitter ID must be a positive integer.");
            if (dto == null)
                return BadRequest("Update data is required.");

            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            // B5 IDOR: a Sitter may only update their own profile.
            if (sitterId != currentUserId)
                return Content(HttpStatusCode.Forbidden, "Access denied: you may only update your own profile.");

            try
            {
                _accountService.UpdateSitter(currentUserId, dto);
                return Ok(new { message = "Profile updated." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Update Error: " + ex.Message);
            }
        }

        // ---------------- WORKSTREAM B: GLOBAL AVAILABILITY PAUSE / RESUME ----------------
        [HttpGet]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("availability-status")]
        public IHttpActionResult GetAvailabilityStatus()
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                string status = _accountService.GetSitterAvailabilityStatus(currentUserId);
                return Ok(new
                {
                    sitterId = currentUserId,
                    availabilityStatus = status,
                    isPaused = SitterEligibilityHelper.IsSitterPaused(status)
                });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Error retrieving availability status: " + ex.Message);
            }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("availability-status/pause")]
        public IHttpActionResult PauseAvailability()
        {
            return SetAvailabilityStatusInternal(paused: true);
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("availability-status/resume")]
        public IHttpActionResult ResumeAvailability()
        {
            return SetAvailabilityStatusInternal(paused: false);
        }

        private IHttpActionResult SetAvailabilityStatusInternal(bool paused)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                string status = _accountService.SetSitterAvailabilityStatus(currentUserId, paused);
                return Ok(new
                {
                    sitterId = currentUserId,
                    availabilityStatus = status,
                    isPaused = paused,
                    message = paused
                        ? "Availability paused. Existing bookings and schedule rules are preserved."
                        : "Availability resumed. Your saved schedule is active again."
                });
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Error updating availability status: " + ex.Message);
            }
        }

        // ---------------- PHASE 7: AUTHORITATIVE WORK AREA & RADIUS ----------------
        [HttpGet]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("work-area")]
        public IHttpActionResult GetWorkArea()
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var wa = SitterWorkAreaHelper.GetWorkArea(db, currentUserId);
                    return Ok(wa);
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Error retrieving work area: " + ex.Message);
            }
        }

        [HttpPut]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("work-area")]
        public IHttpActionResult SaveWorkArea([FromBody] UpdateSitterWorkAreaDto dto)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");
            if (dto == null)
                return BadRequest("Work-area data is required.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var saved = SitterWorkAreaHelper.SaveWorkArea(db, currentUserId, dto.City, dto.Latitude, dto.Longitude, dto.RadiusKm);
                    return Ok(saved);
                }
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Error saving work area: " + ex.Message);
            }
        }

        // ---------------- PHASE 5D (G5/G6): INDIVIDUAL CALENDAR DAYS OFF ----------------
        [HttpGet]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("days-off")]
        public IHttpActionResult GetDaysOff([FromUri] string from = null, [FromUri] string to = null)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            DateTime? fromDate = null;
            DateTime? toDate = null;
            if (!string.IsNullOrWhiteSpace(from))
            {
                if (!SitterDayOffHelper.TryParseDateOnly(from, out var parsedFrom))
                    return BadRequest("Invalid 'from' date. Use yyyy-MM-dd.");
                fromDate = parsedFrom;
            }
            if (!string.IsNullOrWhiteSpace(to))
            {
                if (!SitterDayOffHelper.TryParseDateOnly(to, out var parsedTo))
                    return BadRequest("Invalid 'to' date. Use yyyy-MM-dd.");
                toDate = parsedTo;
            }
            if (fromDate.HasValue && toDate.HasValue && toDate.Value < fromDate.Value)
                return BadRequest("'to' date cannot be earlier than 'from' date.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var items = SitterDayOffHelper.GetDaysOff(db, currentUserId, fromDate, toDate);
                    return Ok(new
                    {
                        sitterId = currentUserId,
                        daysOff = items
                    });
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Error retrieving days off: " + ex.Message);
            }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("days-off")]
        public IHttpActionResult AddDayOff([FromBody] AddDayOffRequestDto dto)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            if (dto == null || !SitterDayOffHelper.TryParseDateOnly(dto.OffDate, out var offDate))
                return BadRequest("A valid 'offDate' in yyyy-MM-dd format is required.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var result = SitterDayOffHelper.AddDayOff(db, currentUserId, offDate, dto.Reason);
                    return Ok(new
                    {
                        dayOff = result.DayOff,
                        alreadyMarked = result.AlreadyMarked,
                        message = result.AlreadyMarked
                            ? $"Day off for {result.DayOff.OffDate} is already marked."
                            : $"Marked {result.DayOff.OffDate} as a day off. Your regular schedule will automatically apply again after this date."
                    });
                }
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Content(HttpStatusCode.Conflict, ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Error saving day off: " + ex.Message);
            }
        }

        [HttpDelete]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("days-off/{offDate}")]
        public IHttpActionResult RemoveDayOff(string offDate)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            if (!SitterDayOffHelper.TryParseDateOnly(offDate, out var parsedDate))
                return BadRequest("A valid date in yyyy-MM-dd format is required.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    bool removed = SitterDayOffHelper.RemoveDayOff(db, currentUserId, parsedDate);
                    if (!removed)
                        return Content(HttpStatusCode.NotFound, $"No day off found for {parsedDate:yyyy-MM-dd}.");

                    return Ok(new
                    {
                        offDate = parsedDate.ToString("yyyy-MM-dd"),
                        removed = true,
                        message = $"Removed day off for {parsedDate:yyyy-MM-dd}. Regular availability is active for this date."
                    });
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Error removing day off: " + ex.Message);
            }
        }

        // ---------------- INDIVIDUAL DATE-SPECIFIC CUSTOM AVAILABILITY INTERVALS ----------------
        [HttpGet]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("custom-dates")]
        public IHttpActionResult GetCustomDateIntervals([FromUri] string from = null, [FromUri] string to = null)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            DateTime? fromDate = null;
            DateTime? toDate = null;
            if (!string.IsNullOrWhiteSpace(from))
            {
                if (!SitterDayOffHelper.TryParseDateOnly(from, out var parsedFrom))
                    return BadRequest("Invalid 'from' date. Use yyyy-MM-dd.");
                fromDate = parsedFrom;
            }
            if (!string.IsNullOrWhiteSpace(to))
            {
                if (!SitterDayOffHelper.TryParseDateOnly(to, out var parsedTo))
                    return BadRequest("Invalid 'to' date. Use yyyy-MM-dd.");
                toDate = parsedTo;
            }

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var intervals = SitterCustomDateIntervalHelper.GetIntervals(db, currentUserId, fromDate, toDate);
                    return Ok(new { sitterId = currentUserId, intervals });
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Error retrieving individual-date availability: " + ex.Message);
            }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("custom-dates")]
        public IHttpActionResult SaveCustomDateInterval([FromBody] SaveCustomDateIntervalRequestDto dto)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            if (dto == null)
                return BadRequest("Request body is required.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var saved = SitterCustomDateIntervalHelper.SaveInterval(db, currentUserId, dto);
                    return Ok(new
                    {
                        interval = saved,
                        message = $"Saved individual-date availability for {saved.AvailableDate} ({saved.StartTime}–{saved.EndTime})."
                    });
                }
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (KeyNotFoundException ex)
            {
                return Content(HttpStatusCode.NotFound, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Content(HttpStatusCode.Conflict, ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Error saving individual-date availability: " + ex.Message);
            }
        }

        [HttpPost]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("custom-dates/upcoming")]
        public IHttpActionResult SaveUpcomingDayAvailability([FromBody] SaveUpcomingDayAvailabilityRequestDto dto)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            if (dto == null || string.IsNullOrWhiteSpace(dto.Weekday))
                return BadRequest("A valid 'weekday' name is required.");

            try
            {
                if (!SitterCustomDateIntervalHelper.TryParseTime(dto.EndTime, out var parsedEnd))
                    return BadRequest("A valid 'endTime' in HH:mm format is required.");

                var resolvedDate = SitterCustomDateIntervalHelper.ResolveNextUpcomingDate(
                    dto.Weekday,
                    DateTime.Now,
                    parsedEnd);

                var mapped = new SaveCustomDateIntervalRequestDto
                {
                    AvailableDate = resolvedDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    StartTime = dto.StartTime,
                    EndTime = dto.EndTime,
                    City = dto.City,
                    Latitude = dto.Latitude,
                    Longitude = dto.Longitude,
                    RadiusKm = dto.RadiusKm,
                    HourlyRate = dto.HourlyRate
                };

                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    var saved = SitterCustomDateIntervalHelper.SaveInterval(db, currentUserId, mapped);
                    return Ok(new
                    {
                        interval = saved,
                        resolvedDate = saved.AvailableDate,
                        weekday = resolvedDate.DayOfWeek.ToString(),
                        message = $"Saved one-time availability for upcoming {resolvedDate.DayOfWeek} ({saved.AvailableDate}, {saved.StartTime}–{saved.EndTime}). It will not repeat weekly."
                    });
                }
            }
            catch (ArgumentException ex)
            {
                return BadRequest(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Content(HttpStatusCode.Conflict, ex.Message);
            }
            catch (Exception ex)
            {
                return BadRequest("Error saving upcoming-day availability: " + ex.Message);
            }
        }

        [HttpDelete]
        [SessionAuthorize(Roles = "Sitter")]
        [Route("custom-dates/{intervalId:int}")]
        public IHttpActionResult DeleteCustomDateInterval(int intervalId)
        {
            int currentUserId = ClaimsPrincipalHelper.GetUserId();
            if (currentUserId <= 0)
                return Content(HttpStatusCode.Unauthorized, "Not authenticated.");

            try
            {
                using (var db = new BabySitterBooking_and_BabyMinderEntities())
                {
                    bool removed = SitterCustomDateIntervalHelper.DeleteInterval(db, currentUserId, intervalId);
                    if (!removed)
                        return Content(HttpStatusCode.NotFound, $"Individual-date availability {intervalId} not found.");

                    return Ok(new
                    {
                        intervalId,
                        removed = true,
                        message = "Individual-date availability removed."
                    });
                }
            }
            catch (Exception ex)
            {
                return BadRequest("Error deleting individual-date availability: " + ex.Message);
            }
        }

    }
}