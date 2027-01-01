using System;
using System.Collections.Generic;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    /// <summary>
    /// Shared babysitter eligibility (age from DOB, additive Gender column) and
    /// global availability-status helpers used across MatchingService, JobService,
    /// JobInvitationService, and BidService.
    /// </summary>
    public static class SitterEligibilityHelper
    {
        public const string StatusAvailable = "Available";
        public const string StatusPaused = "Paused";

        public static bool IsSitterPaused(string availabilityStatus)
        {
            return string.Equals((availabilityStatus ?? string.Empty).Trim(), StatusPaused, StringComparison.OrdinalIgnoreCase);
        }

        public static int? ComputeAge(DateTime dob, DateTime asOfUtc)
        {
            var today = asOfUtc.Date;
            if (dob.Year < 1920 || dob.Date > today)
                return null;

            int age = today.Year - dob.Year;
            if (dob.Date > today.AddYears(-age))
                age--;

            return age >= 0 ? age : (int?)null;
        }

        public static string NormalizeGenderPreference(string gender)
        {
            if (string.IsNullOrWhiteSpace(gender))
                return null;

            string trimmed = gender.Trim();
            if (string.Equals(trimmed, "Any", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.Equals(trimmed, "Female", StringComparison.OrdinalIgnoreCase))
                return "Female";
            if (string.Equals(trimmed, "Male", StringComparison.OrdinalIgnoreCase))
                return "Male";

            throw new ArgumentException("Preferred gender must be 'Female', 'Male', or 'Any'.");
        }

        public static string NormalizeProfileGender(string gender)
        {
            if (string.IsNullOrWhiteSpace(gender))
                return null;

            string trimmed = gender.Trim();
            if (string.Equals(trimmed, "Female", StringComparison.OrdinalIgnoreCase))
                return "Female";
            if (string.Equals(trimmed, "Male", StringComparison.OrdinalIgnoreCase))
                return "Male";

            throw new ArgumentException("Gender must be 'Female', 'Male', or omitted.");
        }

        public static bool MatchesEligibility(
            DateTime dob,
            string sitterGender,
            int? minAge,
            int? maxAge,
            string preferredGender,
            out string failureReason)
        {
            failureReason = null;

            if (minAge.HasValue && minAge.Value < 18)
                throw new ArgumentException("Minimum age preference cannot be below 18.");
            if (maxAge.HasValue && maxAge.Value < 18)
                throw new ArgumentException("Maximum age preference cannot be below 18.");
            if (minAge.HasValue && maxAge.HasValue && minAge.Value > maxAge.Value)
                throw new ArgumentException("Minimum age cannot exceed maximum age.");

            string normalizedPref = NormalizeGenderPreference(preferredGender);

            if (minAge.HasValue || maxAge.HasValue)
            {
                int? age = ComputeAge(dob, DateTime.UtcNow);
                if (!age.HasValue)
                {
                    failureReason = "This babysitter's age is unavailable and cannot satisfy an age preference.";
                    return false;
                }
                if (minAge.HasValue && age.Value < minAge.Value)
                {
                    failureReason = $"Babysitter age ({age.Value}) is below your minimum preference ({minAge.Value}).";
                    return false;
                }
                if (maxAge.HasValue && age.Value > maxAge.Value)
                {
                    failureReason = $"Babysitter age ({age.Value}) is above your maximum preference ({maxAge.Value}).";
                    return false;
                }
            }

            if (normalizedPref != null)
            {
                if (string.IsNullOrWhiteSpace(sitterGender)
                    || !string.Equals(sitterGender.Trim(), normalizedPref, StringComparison.OrdinalIgnoreCase))
                {
                    failureReason = string.IsNullOrWhiteSpace(sitterGender)
                        ? "This babysitter's gender is not specified and cannot satisfy a gender preference."
                        : $"Babysitter gender ({sitterGender.Trim()}) does not match your preference ({normalizedPref}).";
                    return false;
                }
            }

            return true;
        }

        public static bool HasGenderColumn(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null)
                return false;

            int exists = db.Database.SqlQuery<int>(
                "SELECT CASE WHEN COL_LENGTH('dbo.Babysitter', 'Gender') IS NOT NULL THEN 1 ELSE 0 END").FirstOrDefault();
            return exists == 1;
        }

        public static Dictionary<int, string> GetSitterGenders(BabySitterBooking_and_BabyMinderEntities db, IEnumerable<int> sitterIds)
        {
            var result = new Dictionary<int, string>();
            if (db == null || sitterIds == null)
                return result;

            if (!HasGenderColumn(db))
                return result;

            var ids = sitterIds.Where(id => id > 0).Distinct().ToList();
            if (ids.Count == 0)
                return result;

            string csv = string.Join(",", ids);
            var rows = db.Database.SqlQuery<SitterGenderRow>(
                "SELECT Sitter_ID AS SitterId, Gender FROM dbo.Babysitter WHERE Sitter_ID IN (" + csv + ") AND IsDeleted = 0").ToList();

            foreach (var r in rows)
                result[r.SitterId] = string.IsNullOrWhiteSpace(r.Gender) ? null : r.Gender.Trim();

            return result;
        }

        public static string GetSitterGender(BabySitterBooking_and_BabyMinderEntities db, int sitterId)
        {
            if (db == null || sitterId <= 0 || !HasGenderColumn(db))
                return null;

            var val = db.Database.SqlQuery<string>(
                "SELECT TOP 1 Gender FROM dbo.Babysitter WHERE Sitter_ID = @p0 AND IsDeleted = 0",
                sitterId).FirstOrDefault();

            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }

        public static void SetSitterGender(BabySitterBooking_and_BabyMinderEntities db, int sitterId, string gender)
        {
            if (db == null || sitterId <= 0)
                return;

            string normalized = NormalizeProfileGender(gender);
            if (!HasGenderColumn(db))
            {
                if (normalized != null)
                    throw new InvalidOperationException("Gender profile storage is not available in the current database schema.");
                return;
            }

            db.Database.ExecuteSqlCommand(
                "UPDATE dbo.Babysitter SET Gender = @p0 WHERE Sitter_ID = @p1 AND IsDeleted = 0",
                (object)normalized ?? DBNull.Value,
                sitterId);
        }

        private sealed class SitterGenderRow
        {
            public int SitterId { get; set; }
            public string Gender { get; set; }
        }
    }
}
