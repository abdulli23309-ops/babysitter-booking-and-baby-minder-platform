using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using WebApplication2.DTOs;
using WebApplication2.Models;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class SoothingMediaService : ISoothingMediaService, IDisposable
    {
        private readonly BabySitterBooking_and_BabyMinderEntities _db;
        private readonly bool _ownsContext;
        private const long MaxMediaSizeBytes = 50 * 1024 * 1024; // 50 MB

        public SoothingMediaService() : this(new BabySitterBooking_and_BabyMinderEntities(), ownsContext: true)
        {
        }

        public SoothingMediaService(BabySitterBooking_and_BabyMinderEntities db, bool ownsContext = false)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _ownsContext = ownsContext;
        }

        private string GetStorageDirectory()
        {
            string configured = System.Configuration.ConfigurationManager.AppSettings["SoothingMediaStorageRoot"];
            string target = !string.IsNullOrWhiteSpace(configured)
                ? configured.Trim()
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "App_Data", "SoothingMedia");
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
            }
            return target;
        }

        public SoothingMediaDto SaveSoothingMedia(int childId, int parentId, string originalFileName, string contentType, byte[] fileData, int? durationSeconds)
        {
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));
            if (parentId <= 0)
                throw new ArgumentException("Parent ID must be positive.", nameof(parentId));
            if (fileData == null || fileData.Length == 0)
                throw new ArgumentException("Media file data is required.", nameof(fileData));
            if (fileData.Length > MaxMediaSizeBytes)
                throw new ArgumentException("File size exceeds 50 MB limit.");

            // Verify child ownership / relationship
            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            // Caller must be mother (primary parent)
            if (child.Parent_ID != parentId)
                throw new UnauthorizedAccessException("Only the mother / primary parent of this child can manage personal soothing media.");

            // Validate actual file signature (magic bytes) rather than trusting filename or client-supplied Content-Type
            var detected = DetectMediaFormatFromBytes(fileData, contentType);
            if (detected == null)
            {
                throw new ArgumentException("Unsupported or invalid media file. File contents must be a valid video or audio format (WebM, MP4, MOV, OGG, MP3, WAV, M4A).");
            }

            string ext = detected.Item1;
            string safeContentType = detected.Item2;

            string storageDir = GetStorageDirectory();
            string childDir = Path.Combine(storageDir, childId.ToString());
            if (!Directory.Exists(childDir))
                Directory.CreateDirectory(childDir);

            string safeFileName = $"soothe_{Guid.NewGuid():N}{ext}";
            string fullPath = Path.Combine(childDir, safeFileName);

            File.WriteAllBytes(fullPath, fileData);

            var nowUtc = DateTime.UtcNow;

            // Deactivate any prior active video for this child
            _db.Database.ExecuteSqlCommand(
                "UPDATE ChildSoothingMedia SET IsActive = 0, UpdatedAtUtc = @p0 WHERE Child_ID = @p1 AND IsActive = 1",
                nowUtc, childId);

            int mediaId = _db.Database.SqlQuery<int>(
                "INSERT INTO ChildSoothingMedia " +
                "(Child_ID, Parent_ID, FileName, ContentType, FileSize, StoragePath, DurationSeconds, IsActive, CreatedAtUtc, UpdatedAtUtc, IsDeleted) " +
                "VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, 1, @p7, @p7, 0); " +
                "SELECT CAST(SCOPE_IDENTITY() AS INT);",
                childId, parentId, safeFileName, safeContentType, fileData.Length, fullPath, (object)durationSeconds ?? DBNull.Value, nowUtc).Single();

            return new SoothingMediaDto
            {
                SoothingMediaId = mediaId,
                ChildId = childId,
                ChildName = child.ChildName,
                ParentId = parentId,
                FileName = safeFileName,
                ContentType = safeContentType,
                FileSize = fileData.Length,
                DurationSeconds = durationSeconds,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc,
                StreamUrl = $"/api/family/children/{childId}/soothing-media/stream"
            };
        }

        public SoothingMediaDto GetSoothingMedia(int childId, int callerUserId)
        {
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            EnsureAuthorizedForChild(childId, callerUserId);

            var row = _db.Database.SqlQuery<SoothingMediaRow>(
                "SELECT SoothingMedia_ID, Child_ID, Parent_ID, FileName, ContentType, FileSize, StoragePath, DurationSeconds, IsActive, CreatedAtUtc, UpdatedAtUtc " +
                "FROM ChildSoothingMedia WHERE Child_ID = @p0 AND IsActive = 1 AND IsDeleted = 0",
                childId).FirstOrDefault();

            if (row == null) return null;

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId);

            return new SoothingMediaDto
            {
                SoothingMediaId = row.SoothingMedia_ID,
                ChildId = row.Child_ID,
                ChildName = child?.ChildName,
                ParentId = row.Parent_ID,
                FileName = row.FileName,
                ContentType = row.ContentType,
                FileSize = row.FileSize,
                DurationSeconds = row.DurationSeconds,
                IsActive = row.IsActive,
                CreatedAtUtc = row.CreatedAtUtc,
                UpdatedAtUtc = row.UpdatedAtUtc,
                StreamUrl = $"/api/family/children/{childId}/soothing-media/stream"
            };
        }

        public Tuple<string, string, string> GetMediaFileForStream(int childId, int callerUserId)
        {
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            EnsureAuthorizedForChild(childId, callerUserId);

            var row = _db.Database.SqlQuery<SoothingMediaRow>(
                "SELECT SoothingMedia_ID, Child_ID, Parent_ID, FileName, ContentType, FileSize, StoragePath, DurationSeconds, IsActive, CreatedAtUtc, UpdatedAtUtc " +
                "FROM ChildSoothingMedia WHERE Child_ID = @p0 AND IsActive = 1 AND IsDeleted = 0",
                childId).FirstOrDefault();

            if (row == null || !File.Exists(row.StoragePath))
                throw new KeyNotFoundException("No active soothing media file found for this child.");

            return new Tuple<string, string, string>(row.StoragePath, row.ContentType, row.FileName);
        }

        public bool DeleteSoothingMedia(int childId, int parentId)
        {
            if (childId <= 0)
                throw new ArgumentException("Child ID must be positive.", nameof(childId));

            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            if (child.Parent_ID != parentId)
                throw new UnauthorizedAccessException("Only the mother / primary parent of this child can delete the soothing video.");

            var rows = _db.Database.SqlQuery<SoothingMediaRow>(
                "SELECT SoothingMedia_ID, Child_ID, Parent_ID, FileName, ContentType, FileSize, StoragePath, DurationSeconds, IsActive, CreatedAtUtc, UpdatedAtUtc " +
                "FROM ChildSoothingMedia WHERE Child_ID = @p0 AND IsDeleted = 0",
                childId).ToList();

            var nowUtc = DateTime.UtcNow;

            _db.Database.ExecuteSqlCommand(
                "UPDATE ChildSoothingMedia SET IsActive = 0, IsDeleted = 1, UpdatedAtUtc = @p0 WHERE Child_ID = @p1",
                nowUtc, childId);

            // Clean up files
            foreach (var r in rows)
            {
                try
                {
                    if (File.Exists(r.StoragePath))
                        File.Delete(r.StoragePath);
                }
                catch { }
            }

            return true;
        }

        private void EnsureAuthorizedForChild(int childId, int callerUserId)
        {
            var child = _db.Children.FirstOrDefault(c => c.Child_ID == childId && !c.IsDeleted);
            if (child == null)
                throw new KeyNotFoundException("Child not found.");

            // 1. Direct primary parent
            if (child.Parent_ID == callerUserId)
                return;

            // 2. Primary ChildGuardian (IsPrimary = 1)
            int isPrimaryGuardian = _db.Database.SqlQuery<int>(
                "SELECT COUNT(1) FROM ChildGuardian WHERE Child_ID = @p0 AND Parent_ID = @p1 AND IsPrimary = 1 AND IsDeleted = 0",
                childId, callerUserId).Single();
            if (isPrimaryGuardian > 0)
                return;

            // 3. Approved CoParent who has active ChildGuardian access to this specific child
            // (Emergency Guardians without CoParent membership cannot access parent-only media management.)
            int isPermittedCoParent = _db.Database.SqlQuery<int>(
                @"SELECT COUNT(1)
                  FROM FamilyMember fm
                  INNER JOIN FamilyAccount fa ON fa.Family_ID = fm.Family_ID AND fa.IsDeleted = 0
                  INNER JOIN ChildGuardian cg ON cg.Child_ID = @p2 AND cg.Parent_ID = fm.Parent_ID AND cg.IsDeleted = 0
                  WHERE fa.PrimaryParent_ID = @p0
                    AND fm.Parent_ID = @p1
                    AND fm.MemberRole = 'CoParent'
                    AND fm.Status = 'Approved'
                    AND fm.IsDeleted = 0",
                child.Parent_ID, callerUserId, childId).Single();

            if (isPermittedCoParent > 0)
                return;

            throw new UnauthorizedAccessException("You are not authorized to access this child's private soothing media.");
        }

        private static Tuple<string, string> DetectMediaFormatFromBytes(byte[] data, string hintContentType)
        {
            if (data == null || data.Length < 4)
                return null;

            // WebM / Matroska: 1A 45 DF A3
            if (data[0] == 0x1A && data[1] == 0x45 && data[2] == 0xDF && data[3] == 0xA3)
            {
                bool isAudioOnlyHint = !string.IsNullOrWhiteSpace(hintContentType) &&
                    hintContentType.StartsWith("audio/webm", StringComparison.OrdinalIgnoreCase);
                return Tuple.Create(".webm", isAudioOnlyHint ? "audio/webm" : "video/webm");
            }

            // ISO Base Media File Format (MP4, M4A, MOV): bytes 4..7 == 'ftyp'
            if (data.Length >= 12 &&
                data[4] == 0x66 && data[5] == 0x74 && data[6] == 0x79 && data[7] == 0x70)
            {
                string brand = System.Text.Encoding.ASCII.GetString(data, 8, 4);
                if (string.Equals(brand, "qt  ", StringComparison.Ordinal))
                    return Tuple.Create(".mov", "video/quicktime");
                if (string.Equals(brand, "M4A ", StringComparison.OrdinalIgnoreCase))
                    return Tuple.Create(".m4a", "audio/mp4");
                return Tuple.Create(".mp4", "video/mp4");
            }

            // Ogg: 'OggS'
            if (data[0] == 0x4F && data[1] == 0x67 && data[2] == 0x67 && data[3] == 0x53)
            {
                bool isAudioHint = !string.IsNullOrWhiteSpace(hintContentType) &&
                    hintContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
                return Tuple.Create(".ogg", isAudioHint ? "audio/ogg" : "video/ogg");
            }

            // WAV: 'RIFF'....'WAVE'
            if (data.Length >= 12 &&
                data[0] == 0x52 && data[1] == 0x49 && data[2] == 0x46 && data[3] == 0x46 &&
                data[8] == 0x57 && data[9] == 0x41 && data[10] == 0x56 && data[11] == 0x45)
            {
                return Tuple.Create(".wav", "audio/wav");
            }

            // MP3: 'ID3' tag or MPEG audio frame sync (11 set bits)
            if ((data[0] == 0x49 && data[1] == 0x44 && data[2] == 0x33) ||
                (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0))
            {
                return Tuple.Create(".mp3", "audio/mpeg");
            }

            return null;
        }

        private static string ResolveSafeContentType(string ext, string originalContentType)
        {
            switch (ext)
            {
                case ".webm":
                    return !string.IsNullOrWhiteSpace(originalContentType) && originalContentType.Contains("webm")
                        ? originalContentType
                        : "video/webm";
                case ".mp4":
                    return "video/mp4";
                case ".mov":
                    return "video/quicktime";
                case ".ogg":
                    return !string.IsNullOrWhiteSpace(originalContentType) && originalContentType.Contains("audio")
                        ? "audio/ogg"
                        : "video/ogg";
                case ".mp3":
                    return "audio/mpeg";
                case ".wav":
                    return "audio/wav";
                case ".m4a":
                    return "audio/mp4";
                default:
                    return string.IsNullOrWhiteSpace(originalContentType) ? "application/octet-stream" : originalContentType;
            }
        }

        public void Dispose()
        {
            if (_ownsContext)
            {
                _db.Dispose();
            }
        }

        private class SoothingMediaRow
        {
            public int SoothingMedia_ID { get; set; }
            public int Child_ID { get; set; }
            public int Parent_ID { get; set; }
            public string FileName { get; set; }
            public string ContentType { get; set; }
            public long FileSize { get; set; }
            public string StoragePath { get; set; }
            public int? DurationSeconds { get; set; }
            public bool IsActive { get; set; }
            public DateTime CreatedAtUtc { get; set; }
            public DateTime? UpdatedAtUtc { get; set; }
        }
    }
}
