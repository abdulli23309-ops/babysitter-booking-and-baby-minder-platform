using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class ChildPreferenceDto
    {
        public int? MinChildAgeYears { get; set; }
        public int? MaxChildAgeYears { get; set; }
        public string PreferredChildGender { get; set; }
        public bool AcceptsMultipleChildren { get; set; }
        public int? MaxChildrenPerBooking { get; set; }
    }

    public class ChildEligibilityResultDto
    {
        public int ChildId { get; set; }
        public string ChildName { get; set; }
        public bool IsEligible { get; set; }
        public int? CalculatedAgeYears { get; set; }
        public bool AgeUnavailable { get; set; }
        public string Gender { get; set; }
        public string ReasonCode { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Shared babysitter child-age and child-gender preference helper (B1-B7).
    /// Queries additive dbo.Babysitter columns via raw SQL with schema-compatibility guards.
    /// </summary>
    public static class ChildEligibilityHelper
    {
        private sealed class SitterPrefRow
        {
            public int Sitter_ID { get; set; }
            public int? PreferredChildMinAgeYears { get; set; }
            public int? PreferredChildMaxAgeYears { get; set; }
            public string PreferredChildGender { get; set; }
            public bool? AcceptsMultipleChildren { get; set; }
            public int? MaxChildrenPerBooking { get; set; }
        }

        public static bool HasMultiChildColumns(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            try
            {
                return db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN " +
                    "COL_LENGTH(N'dbo.Babysitter', N'AcceptsMultipleChildren') IS NOT NULL AND " +
                    "COL_LENGTH(N'dbo.Babysitter', N'MaxChildrenPerBooking') IS NOT NULL " +
                    "THEN 1 ELSE 0 END")
                    .FirstOrDefault() == 1;
            }
            catch
            {
                return false;
            }
        }

        public static int? ValidateMultiChildPreference(bool acceptsMultipleChildren, int? maxChildrenPerBooking)
        {
            if (!acceptsMultipleChildren)
                return null;

            if (!maxChildrenPerBooking.HasValue)
                throw new ArgumentException("Maximum child capacity is required when accepting multiple children.");
            if (maxChildrenPerBooking.Value < 2)
                throw new ArgumentException("Maximum child capacity must be at least 2 when accepting multiple children.");
            if (maxChildrenPerBooking.Value > 20)
                throw new ArgumentException("Maximum child capacity cannot exceed 20.");

            return maxChildrenPerBooking.Value;
        }

        public static bool HasChildPreferenceColumns(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            try
            {
                return db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN " +
                    "COL_LENGTH(N'dbo.Babysitter', N'PreferredChildMinAgeYears') IS NOT NULL AND " +
                    "COL_LENGTH(N'dbo.Babysitter', N'PreferredChildMaxAgeYears') IS NOT NULL AND " +
                    "COL_LENGTH(N'dbo.Babysitter', N'PreferredChildGender') IS NOT NULL " +
                    "THEN 1 ELSE 0 END")
                    .FirstOrDefault() == 1;
            }
            catch
            {
                return false;
            }
        }

        public static int? ComputeChildAgeYears(DateTime? dob, DateTime serviceDate)
        {
            if (!dob.HasValue)
                return null;

            var birth = dob.Value.Date;
            var target = serviceDate.Date;

            if (birth.Year < 1920 || birth > target)
                return null;

            int age = target.Year - birth.Year;
            if (birth > target.AddYears(-age))
                age--;

            return age >= 0 ? age : (int?)null;
        }

        public static string NormalizeChildGenderPreference(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            string t = raw.Trim();
            if (string.Equals(t, "Any", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "All", StringComparison.OrdinalIgnoreCase))
                return null;

            if (string.Equals(t, "Male", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Boy", StringComparison.OrdinalIgnoreCase))
                return "Male";

            if (string.Equals(t, "Female", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Girl", StringComparison.OrdinalIgnoreCase))
                return "Female";

            throw new ArgumentException("Preferred child gender must be 'Male' (Boy), 'Female' (Girl), or 'Any'.");
        }

        public static string NormalizeChildGenderValue(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            string t = raw.Trim();
            if (string.Equals(t, "Male", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Boy", StringComparison.OrdinalIgnoreCase))
                return "Male";

            if (string.Equals(t, "Female", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Girl", StringComparison.OrdinalIgnoreCase))
                return "Female";

            return null;
        }

        public static void ValidateChildPreferences(int? minAge, int? maxAge, string preferredGender, out string normalizedGender)
        {
            if (minAge.HasValue && minAge.Value < 0)
                throw new ArgumentException("Minimum preferred child age cannot be negative.");
            if (maxAge.HasValue && maxAge.Value < 0)
                throw new ArgumentException("Maximum preferred child age cannot be negative.");
            if (minAge.HasValue && maxAge.HasValue && maxAge.Value < minAge.Value)
                throw new ArgumentException("Maximum preferred child age cannot be lower than minimum preferred child age.");

            normalizedGender = NormalizeChildGenderPreference(preferredGender);
        }

        public static ChildPreferenceDto GetSitterChildPreferences(BabySitterBooking_and_BabyMinderEntities db, int sitterId)
        {
            bool hasChildCols = HasChildPreferenceColumns(db);
            bool hasMultiCols = HasMultiChildColumns(db);
            if (sitterId <= 0 || (!hasChildCols && !hasMultiCols))
                return new ChildPreferenceDto();

            string selectCols = "Sitter_ID, " +
                (hasChildCols ? "PreferredChildMinAgeYears, PreferredChildMaxAgeYears, PreferredChildGender, " : "CAST(NULL AS INT) AS PreferredChildMinAgeYears, CAST(NULL AS INT) AS PreferredChildMaxAgeYears, CAST(NULL AS NVARCHAR(20)) AS PreferredChildGender, ") +
                (hasMultiCols ? "AcceptsMultipleChildren, MaxChildrenPerBooking " : "CAST(0 AS BIT) AS AcceptsMultipleChildren, CAST(NULL AS INT) AS MaxChildrenPerBooking ");

            var row = db.Database.SqlQuery<SitterPrefRow>(
                "SELECT " + selectCols + "FROM dbo.Babysitter WHERE Sitter_ID = @p0",
                sitterId).FirstOrDefault();

            if (row == null)
                return new ChildPreferenceDto();

            return new ChildPreferenceDto
            {
                MinChildAgeYears = row.PreferredChildMinAgeYears,
                MaxChildAgeYears = row.PreferredChildMaxAgeYears,
                PreferredChildGender = row.PreferredChildGender,
                AcceptsMultipleChildren = row.AcceptsMultipleChildren == true,
                MaxChildrenPerBooking = row.AcceptsMultipleChildren == true ? row.MaxChildrenPerBooking : null
            };
        }

        public static Dictionary<int, ChildPreferenceDto> GetSitterChildPreferencesMap(
            BabySitterBooking_and_BabyMinderEntities db,
            IEnumerable<int> sitterIds)
        {
            var result = new Dictionary<int, ChildPreferenceDto>();
            var ids = sitterIds?.Where(x => x > 0).Distinct().ToList() ?? new List<int>();
            bool hasChildCols = HasChildPreferenceColumns(db);
            bool hasMultiCols = HasMultiChildColumns(db);
            if (ids.Count == 0 || (!hasChildCols && !hasMultiCols))
                return result;

            string selectCols = "Sitter_ID, " +
                (hasChildCols ? "PreferredChildMinAgeYears, PreferredChildMaxAgeYears, PreferredChildGender, " : "CAST(NULL AS INT) AS PreferredChildMinAgeYears, CAST(NULL AS INT) AS PreferredChildMaxAgeYears, CAST(NULL AS NVARCHAR(20)) AS PreferredChildGender, ") +
                (hasMultiCols ? "AcceptsMultipleChildren, MaxChildrenPerBooking " : "CAST(0 AS BIT) AS AcceptsMultipleChildren, CAST(NULL AS INT) AS MaxChildrenPerBooking ");

            var rows = db.Database.SqlQuery<SitterPrefRow>(
                "SELECT " + selectCols + "FROM dbo.Babysitter WHERE Sitter_ID IN (" + string.Join(",", ids) + ")").ToList();

            foreach (var r in rows)
            {
                result[r.Sitter_ID] = new ChildPreferenceDto
                {
                    MinChildAgeYears = r.PreferredChildMinAgeYears,
                    MaxChildAgeYears = r.PreferredChildMaxAgeYears,
                    PreferredChildGender = r.PreferredChildGender,
                    AcceptsMultipleChildren = r.AcceptsMultipleChildren == true,
                    MaxChildrenPerBooking = r.AcceptsMultipleChildren == true ? r.MaxChildrenPerBooking : null
                };
            }
            return result;
        }

        public static void SetSitterChildPreferences(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int? minAge,
            int? maxAge,
            string preferredGender,
            bool updateMinAge = true,
            bool updateMaxAge = true,
            bool updateGender = true,
            bool updateMultiChild = false,
            bool? acceptsMultipleChildren = null,
            int? maxChildrenPerBooking = null)
        {
            ValidateChildPreferences(minAge, maxAge, preferredGender, out string normalizedGender);

            bool hasChildCols = HasChildPreferenceColumns(db);
            bool hasMultiCols = HasMultiChildColumns(db);

            if (!hasChildCols && (updateMinAge || updateMaxAge || updateGender))
            {
                if (minAge.HasValue || maxAge.HasValue || normalizedGender != null)
                    throw new InvalidOperationException("Child preference columns are not provisioned in this database.");
            }

            if (!hasMultiCols && updateMultiChild)
            {
                throw new InvalidOperationException("Multi-child capacity columns are not provisioned in this database.");
            }

            var existing = GetSitterChildPreferences(db, sitterId);
            int? finalMin = updateMinAge ? minAge : existing.MinChildAgeYears;
            int? finalMax = updateMaxAge ? maxAge : existing.MaxChildAgeYears;
            string finalGender = updateGender ? normalizedGender : existing.PreferredChildGender;

            if (finalMin.HasValue && finalMax.HasValue && finalMax.Value < finalMin.Value)
                throw new ArgumentException("Maximum preferred child age cannot be lower than minimum preferred child age.");

            if (hasChildCols && (updateMinAge || updateMaxAge || updateGender))
            {
                db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.Babysitter SET PreferredChildMinAgeYears = @min, PreferredChildMaxAgeYears = @max, PreferredChildGender = @gen WHERE Sitter_ID = @id",
                    new SqlParameter("@min", (object)finalMin ?? DBNull.Value),
                    new SqlParameter("@max", (object)finalMax ?? DBNull.Value),
                    new SqlParameter("@gen", (object)finalGender ?? DBNull.Value),
                    new SqlParameter("@id", sitterId));
            }

            if (hasMultiCols && updateMultiChild)
            {
                bool finalAccepts = acceptsMultipleChildren ?? existing.AcceptsMultipleChildren;
                int? finalCapInput = acceptsMultipleChildren == false
                    ? (int?)null
                    : (maxChildrenPerBooking ?? existing.MaxChildrenPerBooking);
                int? finalCap = ValidateMultiChildPreference(finalAccepts, finalCapInput);

                db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.Babysitter SET AcceptsMultipleChildren = @acc, MaxChildrenPerBooking = @cap WHERE Sitter_ID = @id",
                    new SqlParameter("@acc", finalAccepts),
                    new SqlParameter("@cap", (object)finalCap ?? DBNull.Value),
                    new SqlParameter("@id", sitterId));
            }
        }

        public static void ValidateCapacityForSitter(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            int childCount)
        {
            if (childCount <= 1)
                return;

            if (!HasMultiChildColumns(db))
                return;

            var prefs = GetSitterChildPreferences(db, sitterId);
            if (!prefs.AcceptsMultipleChildren)
            {
                throw new InvalidOperationException(
                    "This babysitter does not accept more than one child in the same booking.");
            }

            int maxCap = prefs.MaxChildrenPerBooking ?? 1;
            if (maxCap < childCount)
            {
                throw new InvalidOperationException(
                    $"This babysitter accepts at most {maxCap} child{(maxCap == 1 ? "" : "ren")} in the same booking (requested {childCount}).");
            }
        }

        public static ChildEligibilityResultDto EvaluateChildForSitter(
            Child child,
            ChildPreferenceDto prefs,
            DateTime serviceDate)
        {
            if (child == null || child.IsDeleted)
            {
                return new ChildEligibilityResultDto
                {
                    ChildId = child?.Child_ID ?? 0,
                    ChildName = child?.ChildName,
                    IsEligible = false,
                    AgeUnavailable = true,
                    ReasonCode = "CHILD_UNAVAILABLE",
                    Reason = "Child information unavailable."
                };
            }

            int? ageYears = ComputeChildAgeYears(child.DOB, serviceDate);
            bool hasAgePref = prefs != null && (prefs.MinChildAgeYears.HasValue || prefs.MaxChildAgeYears.HasValue);
            string prefGender = prefs != null ? NormalizeChildGenderPreference(prefs.PreferredChildGender) : null;

            if (hasAgePref)
            {
                if (!ageYears.HasValue)
                {
                    return new ChildEligibilityResultDto
                    {
                        ChildId = child.Child_ID,
                        ChildName = child.ChildName,
                        IsEligible = false,
                        CalculatedAgeYears = null,
                        AgeUnavailable = true,
                        Gender = child.Gender,
                        ReasonCode = "AGE_UNAVAILABLE",
                        Reason = "Child information unavailable."
                    };
                }

                if (prefs.MinChildAgeYears.HasValue && ageYears.Value < prefs.MinChildAgeYears.Value)
                {
                    return new ChildEligibilityResultDto
                    {
                        ChildId = child.Child_ID,
                        ChildName = child.ChildName,
                        IsEligible = false,
                        CalculatedAgeYears = ageYears,
                        Gender = child.Gender,
                        ReasonCode = "BELOW_MIN_AGE",
                        Reason = $"Below minimum accepted age (child is {ageYears.Value} yrs; sitter accepts {prefs.MinChildAgeYears.Value}+ yrs)."
                    };
                }

                if (prefs.MaxChildAgeYears.HasValue && ageYears.Value > prefs.MaxChildAgeYears.Value)
                {
                    return new ChildEligibilityResultDto
                    {
                        ChildId = child.Child_ID,
                        ChildName = child.ChildName,
                        IsEligible = false,
                        CalculatedAgeYears = ageYears,
                        Gender = child.Gender,
                        ReasonCode = "AGE_EXCEEDED",
                        Reason = $"Age exceeded (child is {ageYears.Value} yrs; sitter accepts up to {prefs.MaxChildAgeYears.Value} yrs)."
                    };
                }
            }

            if (prefGender != null)
            {
                string childNormGender = NormalizeChildGenderValue(child.Gender);
                if (childNormGender == null)
                {
                    return new ChildEligibilityResultDto
                    {
                        ChildId = child.Child_ID,
                        ChildName = child.ChildName,
                        IsEligible = false,
                        CalculatedAgeYears = ageYears,
                        AgeUnavailable = !ageYears.HasValue,
                        Gender = child.Gender,
                        ReasonCode = "GENDER_UNAVAILABLE",
                        Reason = "Child information unavailable."
                    };
                }

                if (!string.Equals(childNormGender, prefGender, StringComparison.OrdinalIgnoreCase))
                {
                    return new ChildEligibilityResultDto
                    {
                        ChildId = child.Child_ID,
                        ChildName = child.ChildName,
                        IsEligible = false,
                        CalculatedAgeYears = ageYears,
                        Gender = child.Gender,
                        ReasonCode = "GENDER_MISMATCH",
                        Reason = $"Child gender not accepted (sitter accepts {prefGender} children)."
                    };
                }
            }

            return new ChildEligibilityResultDto
            {
                ChildId = child.Child_ID,
                ChildName = child.ChildName,
                IsEligible = true,
                CalculatedAgeYears = ageYears,
                AgeUnavailable = !ageYears.HasValue,
                Gender = child.Gender,
                ReasonCode = null,
                Reason = null
            };
        }

        public static List<ChildEligibilityResultDto> EvaluateAccessibleChildrenForSitter(
            BabySitterBooking_and_BabyMinderEntities db,
            int parentId,
            int sitterId,
            DateTime serviceDate)
        {
            var sitter = db.Babysitters.FirstOrDefault(s => s.Sitter_ID == sitterId && !s.IsDeleted);
            if (sitter == null)
                throw new KeyNotFoundException("Sitter not found.");

            var prefs = GetSitterChildPreferences(db, sitterId);
            var accessibleIds = GuardianAccessHelper.GetBookingAuthorizedChildIds(db, parentId);
            if (accessibleIds.Count == 0)
                return new List<ChildEligibilityResultDto>();

            var children = db.Children
                .Where(c => !c.IsDeleted && accessibleIds.Contains(c.Child_ID))
                .OrderBy(c => c.Child_ID)
                .ToList();

            return children.Select(c => EvaluateChildForSitter(c, prefs, serviceDate)).ToList();
        }

        public static void ValidateChildrenForSitter(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            IEnumerable<int> childIds,
            DateTime serviceDate)
        {
            var distinctIds = childIds?.Where(id => id > 0).Distinct().ToList() ?? new List<int>();
            if (distinctIds.Count == 0)
                return;

            // Enforce multi-child accommodation & maximum booking capacity on the server
            // regardless of age/gender preference settings.
            ValidateCapacityForSitter(db, sitterId, distinctIds.Count);

            var prefs = GetSitterChildPreferences(db, sitterId);
            if (!prefs.MinChildAgeYears.HasValue && !prefs.MaxChildAgeYears.HasValue && string.IsNullOrWhiteSpace(prefs.PreferredChildGender))
                return;

            var children = db.Children
                .Where(c => distinctIds.Contains(c.Child_ID) && !c.IsDeleted)
                .ToList();

            foreach (var cid in distinctIds)
            {
                var child = children.FirstOrDefault(c => c.Child_ID == cid);
                var eval = EvaluateChildForSitter(child, prefs, serviceDate);
                if (!eval.IsEligible)
                {
                    string prefix = !string.IsNullOrWhiteSpace(eval.ChildName) ? $"{eval.ChildName}: " : string.Empty;
                    throw new InvalidOperationException($"{prefix}{eval.Reason}");
                }
            }
        }

        public static List<int> GetJobChildIds(BabySitterBooking_and_BabyMinderEntities db, Job job)
        {
            if (job == null) return new List<int>();
            var ids = db.Database.SqlQuery<int>(
                "SELECT Child_ID FROM dbo.JobChildren WHERE Job_ID = @p0 AND IsDeleted = 0",
                job.Job_ID).ToList();

            if (job.Child_ID.HasValue && job.Child_ID.Value > 0 && !ids.Contains(job.Child_ID.Value))
                ids.Add(job.Child_ID.Value);

            return ids.Distinct().ToList();
        }
    }
}
