using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class ParentHomeLocationDto
    {
        public bool HasHomeLocation { get; set; }
        public double? HomeLatitude { get; set; }
        public double? HomeLongitude { get; set; }
        public string HomeAddressLabel { get; set; }
    }

    public class UpdateParentHomeLocationDto
    {
        public double? HomeLatitude { get; set; }
        public double? HomeLongitude { get; set; }
        public string HomeAddressLabel { get; set; }
    }

    internal class ParentHomeLocationRow
    {
        public double? HomeLatitude { get; set; }
        public double? HomeLongitude { get; set; }
        public string HomeAddressLabel { get; set; }
        public string Address { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
    }

    /// <summary>
    /// Shared helper for persistent parent OSM home coordinates (outside Model1.edmx).
    /// </summary>
    public static class ParentHomeLocationHelper
    {
        public static bool TryValidateCoordinates(double? lat, double? lng, out string error)
        {
            error = null;
            if (!lat.HasValue || !lng.HasValue)
            {
                error = "Both HomeLatitude and HomeLongitude are required.";
                return false;
            }
            if (double.IsNaN(lat.Value) || double.IsInfinity(lat.Value) || lat.Value < -90.0 || lat.Value > 90.0)
            {
                error = "HomeLatitude must be between -90 and 90.";
                return false;
            }
            if (double.IsNaN(lng.Value) || double.IsInfinity(lng.Value) || lng.Value < -180.0 || lng.Value > 180.0)
            {
                error = "HomeLongitude must be between -180 and 180.";
                return false;
            }
            return true;
        }

        public static ParentHomeLocationDto GetHomeLocation(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0)
                return new ParentHomeLocationDto { HasHomeLocation = false };

            try
            {
                var row = db.Database.SqlQuery<ParentHomeLocationRow>(
                    "SELECT HomeLatitude, HomeLongitude, HomeAddressLabel, Address, Latitude, Longitude " +
                    "FROM dbo.Parent WHERE Parent_ID = @p0 AND IsDeleted = 0",
                    parentId).FirstOrDefault();

                if (row == null)
                    return new ParentHomeLocationDto { HasHomeLocation = false };

                double? lat = row.HomeLatitude ?? row.Latitude;
                double? lng = row.HomeLongitude ?? row.Longitude;
                bool hasCoords = lat.HasValue && lng.HasValue;
                string label = !string.IsNullOrWhiteSpace(row.HomeAddressLabel)
                    ? row.HomeAddressLabel.Trim()
                    : (!string.IsNullOrWhiteSpace(row.Address) ? row.Address.Trim() : null);

                return new ParentHomeLocationDto
                {
                    HasHomeLocation = hasCoords,
                    HomeLatitude = hasCoords ? lat : null,
                    HomeLongitude = hasCoords ? lng : null,
                    HomeAddressLabel = label
                };
            }
            catch (SqlException ex) when (ex.Number == 207)
            {
                // Fallback if additive Home* columns are not present on an unmigrated DB
                var row = db.Database.SqlQuery<ParentHomeLocationRow>(
                    "SELECT CAST(NULL AS FLOAT) AS HomeLatitude, CAST(NULL AS FLOAT) AS HomeLongitude, CAST(NULL AS NVARCHAR(300)) AS HomeAddressLabel, Latitude, Longitude " +
                    "FROM dbo.Parent WHERE Parent_ID = @p0 AND IsDeleted = 0",
                    parentId).FirstOrDefault();

                bool hasCoords = row != null && row.Latitude.HasValue && row.Longitude.HasValue;
                return new ParentHomeLocationDto
                {
                    HasHomeLocation = hasCoords,
                    HomeLatitude = hasCoords ? row.Latitude : null,
                    HomeLongitude = hasCoords ? row.Longitude : null,
                    HomeAddressLabel = null
                };
            }
        }

        public static ParentHomeLocationDto SaveHomeLocation(
            BabySitterBooking_and_BabyMinderEntities db,
            int parentId,
            double lat,
            double lng,
            string label)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));
            if (parentId <= 0)
                throw new ArgumentException("Invalid parent identity.");
            if (!TryValidateCoordinates(lat, lng, out string err))
                throw new ArgumentException(err);

            var parentExists = db.Parents.Any(p => p.Parent_ID == parentId && !p.IsDeleted);
            if (!parentExists)
                throw new KeyNotFoundException("Parent profile not found.");

            string cleanLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
            if (cleanLabel != null && cleanLabel.Length > 300)
                cleanLabel = cleanLabel.Substring(0, 300);

            try
            {
                db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.Parent SET HomeLatitude = @p0, HomeLongitude = @p1, HomeAddressLabel = @p2, " +
                    "Latitude = @p0, Longitude = @p1, " +
                    "Address = CASE WHEN (@p2 IS NOT NULL AND (Address IS NULL OR LTRIM(RTRIM(Address)) = '' OR Address = 'Not Provided')) THEN @p2 ELSE Address END " +
                    "WHERE Parent_ID = @p3 AND IsDeleted = 0",
                    lat, lng, (object)cleanLabel ?? DBNull.Value, parentId);
            }
            catch (SqlException ex) when (ex.Number == 207)
            {
                db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.Parent SET Latitude = @p0, Longitude = @p1 WHERE Parent_ID = @p2 AND IsDeleted = 0",
                    lat, lng, parentId);
            }

            return new ParentHomeLocationDto
            {
                HasHomeLocation = true,
                HomeLatitude = lat,
                HomeLongitude = lng,
                HomeAddressLabel = cleanLabel
            };
        }
    }
}
