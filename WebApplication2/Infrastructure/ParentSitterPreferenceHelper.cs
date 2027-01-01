using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using WebApplication2.Enums;
using WebApplication2.Models;

namespace WebApplication2.Infrastructure
{
    public class FavoriteSitterDto
    {
        public int FavoriteId { get; set; }
        public int SitterId { get; set; }
        public string FullName { get; set; }
        public string PictureAddress { get; set; }
        public decimal HourlyRate { get; set; }
        public int ExperienceYears { get; set; }
        public decimal Rating { get; set; }
        public int? Age { get; set; }
        public string Gender { get; set; }
        public string AvailabilityStatus { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class BlockedSitterDto
    {
        public int BlockId { get; set; }
        public int SitterId { get; set; }
        public string FullName { get; set; }
        public string PictureAddress { get; set; }
        public decimal HourlyRate { get; set; }
        public int ExperienceYears { get; set; }
        public decimal Rating { get; set; }
        public string Reason { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    public class BlockSitterRequestDto
    {
        public string Reason { get; set; }
    }

    /// <summary>
    /// Phase 4A: Persistent parent favorites (wishlist) and parent-initiated babysitter blocking.
    /// Uses additive tables dbo.ParentFavoriteSitter and dbo.ParentBlockedSitter outside Model1.edmx,
    /// with explicit schema-compatibility checks so un-migrated schemas never crash on reads.
    /// </summary>
    public static class ParentSitterPreferenceHelper
    {
        public static bool HasFavoritesTable(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            return db.Database.SqlQuery<int>(
                "SELECT CASE WHEN OBJECT_ID('dbo.ParentFavoriteSitter', 'U') IS NOT NULL THEN 1 ELSE 0 END").FirstOrDefault() == 1;
        }

        public static bool HasBlockedTable(BabySitterBooking_and_BabyMinderEntities db)
        {
            if (db == null) return false;
            return db.Database.SqlQuery<int>(
                "SELECT CASE WHEN OBJECT_ID('dbo.ParentBlockedSitter', 'U') IS NOT NULL THEN 1 ELSE 0 END").FirstOrDefault() == 1;
        }

        public static HashSet<int> GetBlockedSitterIds(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0 || !HasBlockedTable(db))
                return new HashSet<int>();

            var ids = db.Database.SqlQuery<int>(
                "SELECT Sitter_ID FROM dbo.ParentBlockedSitter WHERE Parent_ID = @p0 AND IsActive = 1",
                parentId).ToList();
            return new HashSet<int>(ids);
        }

        public static bool IsSitterBlockedByParent(BabySitterBooking_and_BabyMinderEntities db, int parentId, int sitterId)
        {
            if (db == null || parentId <= 0 || sitterId <= 0 || !HasBlockedTable(db))
                return false;

            return db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM dbo.ParentBlockedSitter WHERE Parent_ID = @p0 AND Sitter_ID = @p1 AND IsActive = 1",
                parentId, sitterId).FirstOrDefault() > 0;
        }

        public static List<FavoriteSitterDto> GetFavoriteSitters(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0 || !HasFavoritesTable(db))
                return new List<FavoriteSitterDto>();

            var blockedIds = GetBlockedSitterIds(db, parentId);
            var rows = db.Database.SqlQuery<FavoriteRow>(
                @"SELECT f.Favorite_ID AS FavoriteId, f.Sitter_ID AS SitterId, f.CreatedAtUtc
                  FROM dbo.ParentFavoriteSitter f
                  INNER JOIN dbo.Babysitter b ON b.Sitter_ID = f.Sitter_ID AND b.IsDeleted = 0
                  WHERE f.Parent_ID = @p0 AND f.IsActive = 1
                  ORDER BY f.CreatedAtUtc DESC",
                parentId).ToList();

            var activeRows = rows.Where(r => !blockedIds.Contains(r.SitterId)).ToList();
            if (activeRows.Count == 0)
                return new List<FavoriteSitterDto>();

            var sitterIds = activeRows.Select(r => r.SitterId).Distinct().ToList();
            var sitters = db.Babysitters.Where(b => sitterIds.Contains(b.Sitter_ID) && !b.IsDeleted)
                .ToDictionary(b => b.Sitter_ID, b => b);
            var genders = SitterEligibilityHelper.GetSitterGenders(db, sitterIds);
            string sitterRole = UserRole.Sitter.ToDisplayString();
            var nowUtc = DateTime.UtcNow;

            var list = new List<FavoriteSitterDto>();
            foreach (var r in activeRows)
            {
                if (!sitters.TryGetValue(r.SitterId, out var s)) continue;
                decimal rating = db.Reviews
                    .Where(rv => !rv.IsDeleted && rv.ReviewFor_ID == s.Sitter_ID && rv.ReviewForRole == sitterRole)
                    .Average(rv => (decimal?)rv.Rating) ?? 0;

                list.Add(new FavoriteSitterDto
                {
                    FavoriteId = r.FavoriteId,
                    SitterId = s.Sitter_ID,
                    FullName = s.FullName,
                    PictureAddress = s.PictureAddress,
                    HourlyRate = s.HourlyRate ?? 0,
                    ExperienceYears = s.ExperienceYears ?? 0,
                    Rating = rating,
                    Age = SitterEligibilityHelper.ComputeAge(s.DOB, nowUtc),
                    Gender = genders.ContainsKey(s.Sitter_ID) ? genders[s.Sitter_ID] : null,
                    AvailabilityStatus = string.IsNullOrWhiteSpace(s.AvailabilityStatus) ? SitterEligibilityHelper.StatusAvailable : s.AvailabilityStatus,
                    CreatedAtUtc = r.CreatedAtUtc
                });
            }
            return list;
        }

        public static FavoriteSitterDto AddFavorite(BabySitterBooking_and_BabyMinderEntities db, int parentId, int sitterId)
        {
            if (parentId <= 0 || sitterId <= 0)
                throw new ArgumentException("Parent ID and Sitter ID must be positive integers.");
            if (!HasFavoritesTable(db))
                throw new InvalidOperationException("Favorites storage is not enabled on the current database schema.");

            var sitter = db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (sitter == null)
                throw new KeyNotFoundException("Babysitter not found.");

            using (var tx = db.Database.BeginTransaction())
            {
                AcquirePrefLock(db, parentId);

                if (IsSitterBlockedByParent(db, parentId, sitterId))
                    throw new InvalidOperationException("You have blocked this babysitter. Unblock them before adding to favorites.");

                var existingId = db.Database.SqlQuery<int>(
                    "SELECT TOP 1 Favorite_ID FROM dbo.ParentFavoriteSitter WITH (UPDLOCK, HOLDLOCK) WHERE Parent_ID = @p0 AND Sitter_ID = @p1 AND IsActive = 1",
                    parentId, sitterId).FirstOrDefault();

                if (existingId == 0)
                {
                    db.Database.ExecuteSqlCommand(
                        "INSERT INTO dbo.ParentFavoriteSitter (Parent_ID, Sitter_ID, IsActive, CreatedAtUtc, UpdatedAtUtc) VALUES (@p0, @p1, 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
                        parentId, sitterId);
                }

                tx.Commit();
            }

            return GetFavoriteSitters(db, parentId).FirstOrDefault(x => x.SitterId == sitterId);
        }

        public static bool RemoveFavorite(BabySitterBooking_and_BabyMinderEntities db, int parentId, int sitterId)
        {
            if (parentId <= 0 || sitterId <= 0)
                throw new ArgumentException("Parent ID and Sitter ID must be positive integers.");
            if (!HasFavoritesTable(db))
                throw new InvalidOperationException("Favorites storage is not enabled on the current database schema.");

            using (var tx = db.Database.BeginTransaction())
            {
                AcquirePrefLock(db, parentId);
                int affected = db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.ParentFavoriteSitter SET IsActive = 0, UpdatedAtUtc = SYSUTCDATETIME() WHERE Parent_ID = @p0 AND Sitter_ID = @p1 AND IsActive = 1",
                    parentId, sitterId);
                tx.Commit();
                return affected > 0;
            }
        }

        public static List<BlockedSitterDto> GetBlockedSitters(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            if (db == null || parentId <= 0 || !HasBlockedTable(db))
                return new List<BlockedSitterDto>();

            var rows = db.Database.SqlQuery<BlockedRow>(
                @"SELECT blk.Block_ID AS BlockId, blk.Sitter_ID AS SitterId, blk.Reason, blk.CreatedAtUtc
                  FROM dbo.ParentBlockedSitter blk
                  INNER JOIN dbo.Babysitter b ON b.Sitter_ID = blk.Sitter_ID AND b.IsDeleted = 0
                  WHERE blk.Parent_ID = @p0 AND blk.IsActive = 1
                  ORDER BY blk.CreatedAtUtc DESC",
                parentId).ToList();

            if (rows.Count == 0)
                return new List<BlockedSitterDto>();

            var sitterIds = rows.Select(r => r.SitterId).Distinct().ToList();
            var sitters = db.Babysitters.Where(b => sitterIds.Contains(b.Sitter_ID) && !b.IsDeleted)
                .ToDictionary(b => b.Sitter_ID, b => b);
            string sitterRole = UserRole.Sitter.ToDisplayString();

            var list = new List<BlockedSitterDto>();
            foreach (var r in rows)
            {
                if (!sitters.TryGetValue(r.SitterId, out var s)) continue;
                decimal rating = db.Reviews
                    .Where(rv => !rv.IsDeleted && rv.ReviewFor_ID == s.Sitter_ID && rv.ReviewForRole == sitterRole)
                    .Average(rv => (decimal?)rv.Rating) ?? 0;

                list.Add(new BlockedSitterDto
                {
                    BlockId = r.BlockId,
                    SitterId = s.Sitter_ID,
                    FullName = s.FullName,
                    PictureAddress = s.PictureAddress,
                    HourlyRate = s.HourlyRate ?? 0,
                    ExperienceYears = s.ExperienceYears ?? 0,
                    Rating = rating,
                    Reason = r.Reason,
                    CreatedAtUtc = r.CreatedAtUtc
                });
            }
            return list;
        }

        public static BlockedSitterDto BlockSitter(BabySitterBooking_and_BabyMinderEntities db, int parentId, int sitterId, string reason)
        {
            if (parentId <= 0 || sitterId <= 0)
                throw new ArgumentException("Parent ID and Sitter ID must be positive integers.");
            if (!HasBlockedTable(db))
                throw new InvalidOperationException("Blocked-sitters storage is not enabled on the current database schema.");

            var sitter = db.Babysitters.FirstOrDefault(b => b.Sitter_ID == sitterId && !b.IsDeleted);
            if (sitter == null)
                throw new KeyNotFoundException("Babysitter not found.");

            string cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            if (cleanReason != null && cleanReason.Length > 300)
                cleanReason = cleanReason.Substring(0, 300);

            using (var tx = db.Database.BeginTransaction())
            {
                AcquirePrefLock(db, parentId);

                // Soft-remove from favorites if present
                if (HasFavoritesTable(db))
                {
                    db.Database.ExecuteSqlCommand(
                        "UPDATE dbo.ParentFavoriteSitter SET IsActive = 0, UpdatedAtUtc = SYSUTCDATETIME() WHERE Parent_ID = @p0 AND Sitter_ID = @p1 AND IsActive = 1",
                        parentId, sitterId);
                }

                var existingId = db.Database.SqlQuery<int>(
                    "SELECT TOP 1 Block_ID FROM dbo.ParentBlockedSitter WITH (UPDLOCK, HOLDLOCK) WHERE Parent_ID = @p0 AND Sitter_ID = @p1 AND IsActive = 1",
                    parentId, sitterId).FirstOrDefault();

                if (existingId == 0)
                {
                    db.Database.ExecuteSqlCommand(
                        "INSERT INTO dbo.ParentBlockedSitter (Parent_ID, Sitter_ID, Reason, IsActive, CreatedAtUtc, UpdatedAtUtc) VALUES (@p0, @p1, @p2, 1, SYSUTCDATETIME(), SYSUTCDATETIME())",
                        new SqlParameter("@p0", SqlDbType.Int) { Value = parentId },
                        new SqlParameter("@p1", SqlDbType.Int) { Value = sitterId },
                        new SqlParameter("@p2", SqlDbType.NVarChar, 300) { Value = (object)cleanReason ?? DBNull.Value });
                }

                tx.Commit();
            }

            return GetBlockedSitters(db, parentId).FirstOrDefault(x => x.SitterId == sitterId);
        }

        public static bool UnblockSitter(BabySitterBooking_and_BabyMinderEntities db, int parentId, int sitterId)
        {
            if (parentId <= 0 || sitterId <= 0)
                throw new ArgumentException("Parent ID and Sitter ID must be positive integers.");
            if (!HasBlockedTable(db))
                throw new InvalidOperationException("Blocked-sitters storage is not enabled on the current database schema.");

            using (var tx = db.Database.BeginTransaction())
            {
                AcquirePrefLock(db, parentId);
                // Unblocking intentionally does NOT restore any prior favorite
                int affected = db.Database.ExecuteSqlCommand(
                    "UPDATE dbo.ParentBlockedSitter SET IsActive = 0, UpdatedAtUtc = SYSUTCDATETIME() WHERE Parent_ID = @p0 AND Sitter_ID = @p1 AND IsActive = 1",
                    parentId, sitterId);
                tx.Commit();
                return affected > 0;
            }
        }

        private static void AcquirePrefLock(BabySitterBooking_and_BabyMinderEntities db, int parentId)
        {
            int rc = db.Database.SqlQuery<int>(
                "DECLARE @rc int; EXEC @rc = sp_getapplock @Resource = @p0, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @rc;",
                $"ParentPref:{parentId}").Single();
            if (rc < 0)
                throw new InvalidOperationException("Could not acquire preference lock.");
        }

        private sealed class FavoriteRow
        {
            public int FavoriteId { get; set; }
            public int SitterId { get; set; }
            public DateTime CreatedAtUtc { get; set; }
        }

        private sealed class BlockedRow
        {
            public int BlockId { get; set; }
            public int SitterId { get; set; }
            public string Reason { get; set; }
            public DateTime CreatedAtUtc { get; set; }
        }
    }
}
