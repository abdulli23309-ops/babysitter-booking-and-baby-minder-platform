using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class SitterWorkAreaDto
    {
        public bool HasWorkArea { get; set; }
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
    }

    public class UpdateSitterWorkAreaDto
    {
        public string City { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? RadiusKm { get; set; }
    }

    /// <summary>
    /// Authoritative sitter work-area & radius persistence on dbo.Babysitter
    /// (outside Model1.edmx via additive SQL columns).
    /// Updating work area/radius never deletes or mutates recurring rules,
    /// custom-date intervals, days off, bookings, pause status, or child preferences.
    /// </summary>
    public static class SitterWorkAreaHelper
    {
        private sealed class WorkAreaRow
        {
            public int Sitter_ID { get; set; }
            public string WorkAreaCity { get; set; }
            public double? WorkAreaLatitude { get; set; }
            public double? WorkAreaLongitude { get; set; }
            public double? WorkAreaRadiusKm { get; set; }
        }

        public static bool HasWorkAreaColumns(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            try
            {
                return db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN " +
                    "COL_LENGTH(N'dbo.Babysitter', N'WorkAreaCity') IS NOT NULL AND " +
                    "COL_LENGTH(N'dbo.Babysitter', N'WorkAreaLatitude') IS NOT NULL AND " +
                    "COL_LENGTH(N'dbo.Babysitter', N'WorkAreaLongitude') IS NOT NULL AND " +
                    "COL_LENGTH(N'dbo.Babysitter', N'WorkAreaRadiusKm') IS NOT NULL " +
                    "THEN 1 ELSE 0 END")
                    .FirstOrDefault() == 1;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryValidate(double? lat, double? lng, double? radiusKm, out string error)
        {
            error = null;
            if (!lat.HasValue || !lng.HasValue)
            {
                error = "Both Latitude and Longitude are required.";
                return false;
            }
            if (double.IsNaN(lat.Value) || double.IsInfinity(lat.Value) || lat.Value < -90.0 || lat.Value > 90.0)
            {
                error = "Latitude must be between -90 and 90.";
                return false;
            }
            if (double.IsNaN(lng.Value) || double.IsInfinity(lng.Value) || lng.Value < -180.0 || lng.Value > 180.0)
            {
                error = "Longitude must be between -180 and 180.";
                return false;
            }
            if (!radiusKm.HasValue || double.IsNaN(radiusKm.Value) || double.IsInfinity(radiusKm.Value) || radiusKm.Value <= 0.0 || radiusKm.Value > 100.0)
            {
                error = "RadiusKm must be greater than 0 and at most 100.";
                return false;
            }
            return true;
        }

        public static SitterWorkAreaDto GetWorkArea(BabySitterBooking_and_BabyMinderEntities db, int sitterId)
        {
            if (sitterId <= 0 || !HasWorkAreaColumns(db))
                return new SitterWorkAreaDto { HasWorkArea = false };

            var row = db.Database.SqlQuery<WorkAreaRow>(
                "SELECT Sitter_ID, WorkAreaCity, WorkAreaLatitude, WorkAreaLongitude, WorkAreaRadiusKm " +
                "FROM dbo.Babysitter WHERE Sitter_ID = @p0 AND IsDeleted = 0",
                sitterId).FirstOrDefault();

            if (row == null)
                return new SitterWorkAreaDto { HasWorkArea = false };

            bool hasCoords = row.WorkAreaLatitude.HasValue && row.WorkAreaLongitude.HasValue && row.WorkAreaRadiusKm.HasValue;
            return new SitterWorkAreaDto
            {
                HasWorkArea = hasCoords,
                City = string.IsNullOrWhiteSpace(row.WorkAreaCity) ? null : row.WorkAreaCity.Trim(),
                Latitude = row.WorkAreaLatitude,
                Longitude = row.WorkAreaLongitude,
                RadiusKm = row.WorkAreaRadiusKm
            };
        }

        public static Dictionary<int, SitterWorkAreaDto> GetWorkAreaMap(
            BabySitterBooking_and_BabyMinderEntities db,
            IEnumerable<int> sitterIds)
        {
            var result = new Dictionary<int, SitterWorkAreaDto>();
            var ids = sitterIds?.Where(x => x > 0).Distinct().ToList() ?? new List<int>();
            if (ids.Count == 0 || !HasWorkAreaColumns(db))
                return result;

            var rows = db.Database.SqlQuery<WorkAreaRow>(
                "SELECT Sitter_ID, WorkAreaCity, WorkAreaLatitude, WorkAreaLongitude, WorkAreaRadiusKm " +
                "FROM dbo.Babysitter WHERE IsDeleted = 0 AND Sitter_ID IN (" + string.Join(",", ids) + ")").ToList();

            foreach (var r in rows)
            {
                bool hasCoords = r.WorkAreaLatitude.HasValue && r.WorkAreaLongitude.HasValue && r.WorkAreaRadiusKm.HasValue;
                result[r.Sitter_ID] = new SitterWorkAreaDto
                {
                    HasWorkArea = hasCoords,
                    City = string.IsNullOrWhiteSpace(r.WorkAreaCity) ? null : r.WorkAreaCity.Trim(),
                    Latitude = r.WorkAreaLatitude,
                    Longitude = r.WorkAreaLongitude,
                    RadiusKm = r.WorkAreaRadiusKm
                };
            }
            return result;
        }

        public static SitterWorkAreaDto SaveWorkArea(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            string city,
            double? lat,
            double? lng,
            double? radiusKm)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (sitterId <= 0) throw new ArgumentException("Invalid sitter identity.");
            if (!TryValidate(lat, lng, radiusKm, out string error))
                throw new ArgumentException(error);
            if (!HasWorkAreaColumns(db))
                throw new InvalidOperationException("Work-area columns are not provisioned in this database.");

            var exists = db.Babysitters.Any(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (!exists)
                throw new KeyNotFoundException("Babysitter not found.");

            string cleanCity = string.IsNullOrWhiteSpace(city) ? null : city.Trim();
            if (cleanCity != null && cleanCity.Length > 200)
                cleanCity = cleanCity.Substring(0, 200);

            db.Database.ExecuteSqlCommand(
                "UPDATE dbo.Babysitter SET WorkAreaCity = @city, WorkAreaLatitude = @lat, WorkAreaLongitude = @lng, WorkAreaRadiusKm = @rad WHERE Sitter_ID = @id AND IsDeleted = 0",
                new SqlParameter("@city", (object)cleanCity ?? DBNull.Value),
                new SqlParameter("@lat", lat.Value),
                new SqlParameter("@lng", lng.Value),
                new SqlParameter("@rad", radiusKm.Value),
                new SqlParameter("@id", sitterId));

            return new SitterWorkAreaDto
            {
                HasWorkArea = true,
                City = cleanCity,
                Latitude = lat.Value,
                Longitude = lng.Value,
                RadiusKm = radiusKm.Value
            };
        }
    }
}
