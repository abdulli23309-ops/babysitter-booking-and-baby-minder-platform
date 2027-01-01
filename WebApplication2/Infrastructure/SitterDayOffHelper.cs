using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class SitterDayOffDto
    {
        public int DayOffId { get; set; }
        public int SitterId { get; set; }
        public string OffDate { get; set; }
        public string Reason { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class AddDayOffRequestDto
    {
        public string OffDate { get; set; }
        public string Reason { get; set; }
    }

    public class AddDayOffResultDto
    {
        public SitterDayOffDto DayOff { get; set; }
        public bool AlreadyMarked { get; set; }
    }

    internal class SitterDayOffRow
    {
        public int DayOff_ID { get; set; }
        public int Sitter_ID { get; set; }
        public DateTime OffDate { get; set; }
        public string Reason { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// Shared helper for calendar-based individual babysitter days off (Phase 5D / G5-G6).
    /// Uses additive dbo.SitterDayOff without altering Model1.edmx or Babysitter.AvailabilityStatus.
    /// </summary>
    public static class SitterDayOffHelper
    {
        private static readonly string[] BlockingJobStatuses =
        {
            "Assigned",
            "SitterArrived",
            "In Progress",
            "InProgress"
        };

        public static bool TryParseDateOnly(string raw, out DateTime date)
        {
            date = default(DateTime);
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            if (!DateTime.TryParseExact(
                raw.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
            {
                return false;
            }

            date = parsed.Date;
            return true;
        }

        public static bool IsDateOff(BabySitterBooking_and_BabyMinderEntities db, int sitterId, DateTime date)
        {
            if (db == null || sitterId <= 0)
                return false;

            try
            {
                int count = db.Database.SqlQuery<int>(
                    "SELECT COUNT(1) FROM dbo.SitterDayOff WHERE Sitter_ID = @p0 AND OffDate = @p1 AND IsDeleted = 0",
                    new SqlParameter("@p0", sitterId),
                    new SqlParameter("@p1", SqlDbType.Date) { Value = date.Date }).FirstOrDefault();
                return count > 0;
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return false;
            }
        }

        public static HashSet<(int SitterId, DateTime OffDate)> GetDaysOffMap(
            BabySitterBooking_and_BabyMinderEntities db,
            IEnumerable<int> sitterIds,
            DateTime minDate,
            DateTime maxDate)
        {
            var map = new HashSet<(int SitterId, DateTime OffDate)>();
            if (db == null || sitterIds == null)
                return map;

            var distinctIds = sitterIds.Where(id => id > 0).Distinct().ToList();
            if (distinctIds.Count == 0)
                return map;

            try
            {
                string idList = string.Join(",", distinctIds);
                var rows = db.Database.SqlQuery<SitterDayOffRow>(
                    "SELECT DayOff_ID, Sitter_ID, OffDate, Reason, CreatedAtUtc " +
                    "FROM dbo.SitterDayOff " +
                    "WHERE IsDeleted = 0 AND Sitter_ID IN (" + idList + ") " +
                    "AND OffDate >= @p0 AND OffDate <= @p1",
                    new SqlParameter("@p0", SqlDbType.Date) { Value = minDate.Date },
                    new SqlParameter("@p1", SqlDbType.Date) { Value = maxDate.Date }).ToList();

                foreach (var r in rows)
                {
                    map.Add((r.Sitter_ID, r.OffDate.Date));
                }
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                return map;
            }

            return map;
        }

        public static List<SitterDayOffDto> GetDaysOff(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            DateTime? fromDate = null,
            DateTime? toDate = null)
        {
            if (db == null || sitterId <= 0)
                return new List<SitterDayOffDto>();

            DateTime effectiveFrom = (fromDate ?? DateTime.Today).Date;
            DateTime effectiveTo = (toDate ?? effectiveFrom.AddDays(365)).Date;

            var rows = db.Database.SqlQuery<SitterDayOffRow>(
                "SELECT DayOff_ID, Sitter_ID, OffDate, Reason, CreatedAtUtc " +
                "FROM dbo.SitterDayOff " +
                "WHERE Sitter_ID = @p0 AND IsDeleted = 0 AND OffDate >= @p1 AND OffDate <= @p2 " +
                "ORDER BY OffDate ASC",
                new SqlParameter("@p0", sitterId),
                new SqlParameter("@p1", SqlDbType.Date) { Value = effectiveFrom },
                new SqlParameter("@p2", SqlDbType.Date) { Value = effectiveTo }).ToList();

            return rows.Select(ToDto).ToList();
        }

        public static AddDayOffResultDto AddDayOff(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            DateTime offDate,
            string reason)
        {
            if (db == null)
                throw new ArgumentNullException(nameof(db));
            if (sitterId <= 0)
                throw new ArgumentException("Invalid babysitter identity.");

            var targetDate = offDate.Date;
            if (targetDate < DateTime.Today)
                throw new ArgumentException($"Cannot mark past date {targetDate:yyyy-MM-dd} as a day off.");

            var sitterExists = db.Babysitters.Any(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (!sitterExists)
                throw new KeyNotFoundException("Babysitter not found.");

            bool hasConfirmedJob = db.Jobs.Any(j =>
                !j.IsDeleted
                && j.AssignedSitter_ID == sitterId
                && DbFunctions.TruncateTime(j.JobDate) == targetDate
                && BlockingJobStatuses.Contains(j.Status));
            if (hasConfirmedJob)
            {
                throw new InvalidOperationException(
                    $"Cannot mark {targetDate:yyyy-MM-dd} as a day off because you have an existing confirmed or active booking on this date.");
            }

            string cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            if (cleanReason != null && cleanReason.Length > 250)
                cleanReason = cleanReason.Substring(0, 250);

            using (var tx = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                string lockName = $"SitterDayOff:{sitterId}:{targetDate:yyyy-MM-dd}";
                int lockCode = db.Database.SqlQuery<int>(
                    "DECLARE @r INT; EXEC @r = sp_getapplock @Resource = @p0, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @r;",
                    lockName).FirstOrDefault();
                if (lockCode < 0)
                    throw new InvalidOperationException("Could not acquire lock to update day off. Please retry.");

                var existing = db.Database.SqlQuery<SitterDayOffRow>(
                    "SELECT TOP 1 DayOff_ID, Sitter_ID, OffDate, Reason, CreatedAtUtc " +
                    "FROM dbo.SitterDayOff " +
                    "WHERE Sitter_ID = @p0 AND OffDate = @p1 AND IsDeleted = 0",
                    new SqlParameter("@p0", sitterId),
                    new SqlParameter("@p1", SqlDbType.Date) { Value = targetDate }).FirstOrDefault();

                if (existing != null)
                {
                    tx.Commit();
                    return new AddDayOffResultDto
                    {
                        DayOff = ToDto(existing),
                        AlreadyMarked = true
                    };
                }

                var inserted = db.Database.SqlQuery<SitterDayOffRow>(
                    "INSERT INTO dbo.SitterDayOff (Sitter_ID, OffDate, Reason, IsDeleted, CreatedAtUtc) " +
                    "OUTPUT INSERTED.DayOff_ID, INSERTED.Sitter_ID, INSERTED.OffDate, INSERTED.Reason, INSERTED.CreatedAtUtc " +
                    "VALUES (@p0, @p1, @p2, 0, SYSUTCDATETIME())",
                    new SqlParameter("@p0", sitterId),
                    new SqlParameter("@p1", SqlDbType.Date) { Value = targetDate },
                    new SqlParameter("@p2", (object)cleanReason ?? DBNull.Value)).FirstOrDefault();

                tx.Commit();
                return new AddDayOffResultDto
                {
                    DayOff = ToDto(inserted),
                    AlreadyMarked = false
                };
            }
        }

        public static bool RemoveDayOff(
            BabySitterBooking_and_BabyMinderEntities db,
            int sitterId,
            DateTime offDate)
        {
            if (db == null || sitterId <= 0)
                return false;

            int affected = db.Database.ExecuteSqlCommand(
                "UPDATE dbo.SitterDayOff SET IsDeleted = 1, UpdatedAtUtc = SYSUTCDATETIME() " +
                "WHERE Sitter_ID = @p0 AND OffDate = @p1 AND IsDeleted = 0",
                new SqlParameter("@p0", sitterId),
                new SqlParameter("@p1", SqlDbType.Date) { Value = offDate.Date });

            return affected > 0;
        }

        private static SitterDayOffDto ToDto(SitterDayOffRow row)
        {
            if (row == null) return null;
            return new SitterDayOffDto
            {
                DayOffId = row.DayOff_ID,
                SitterId = row.Sitter_ID,
                OffDate = row.OffDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Reason = row.Reason,
                CreatedAtUtc = row.CreatedAtUtc
            };
        }
    }
}
