using System;
using System.IO;
using System.Web;
using System.Web.Hosting;
using WebApplication2.DTOs;
using WebApplication2.Services.Interfaces;

namespace WebApplication2.Services.Implementations
{
    public class ImageService : IImageService
    {
        private readonly Func<string, string> _mapPath;

        public ImageService() : this(DefaultMapPath)
        {
        }

        public ImageService(Func<string, string> mapPath)
        {
            _mapPath = mapPath ?? DefaultMapPath;
        }

        private static bool IsStockDefaultFilename(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename)) return true;
            var lower = filename.Trim().ToLowerInvariant();
            if (lower == "default.jpg" ||
                lower == "default_parent.jpg" ||
                lower == "default_parent.jpg.jpg" ||
                lower == "default_sitter.jpg" ||
                lower == "default_sitters.jpg" ||
                lower == "default_child.jpg" ||
                lower == "default_childrens.jpg.jpg" ||
                lower == "sitter1.jpg" ||
                lower == "sitter2.jpg" ||
                lower == "sitter3.jpg" ||
                lower == "parent1.jpg" ||
                lower == "parent2.jpg" ||
                lower == "parent3.jpg" ||
                lower == "parent4.jpg" ||
                lower == "baby1.jpg" ||
                lower == "baby2.jpg" ||
                lower == "baby3.jpg" ||
                lower == "baby4.jpg" ||
                lower == "baby_default.jpg")
            {
                return true;
            }

            return lower.Contains("default_parent") ||
                   lower.Contains("default_sitter") ||
                   lower.Contains("defaultsitter") ||
                   lower.Contains("default_sitters") ||
                   lower.Contains("default_child") ||
                   lower.Contains("baby_default") ||
                   lower.Contains("default-avatar") ||
                   lower.Contains("eidsst") ||
                   lower.Contains("eidparent");
        }

        private static string DefaultMapPath(string virtualPath)
        {
            if (HttpContext.Current != null && HttpContext.Current.Server != null)
            {
                return HttpContext.Current.Server.MapPath(virtualPath);
            }
            return HostingEnvironment.MapPath(virtualPath) ?? virtualPath;
        }

        public ImageFileResult ResolveImage(string type, string filename)
        {
            // B5 hardening: reject path traversal in type and filename segments.
            if (string.IsNullOrWhiteSpace(filename) ||
                filename.Contains("..") ||
                filename.Contains("/") ||
                filename.Contains("\\") ||
                (!string.IsNullOrWhiteSpace(type) && (type.Contains("..") || type.Contains("/") || type.Contains("\\"))))
            {
                return new ImageFileResult { IsValid = false };
            }

            // Reject known stock/default human placeholder filenames so clients render initials instead.
            if (IsStockDefaultFilename(filename))
            {
                return new ImageFileResult { IsValid = true, Exists = false };
            }

            // Determine folder based on type using a normal switch
            string folder;
            switch (type?.Trim().ToLowerInvariant())
            {
                case "parents":
                    folder = "~/Images/Parents/";
                    break;
                case "sitters":
                    folder = "~/Images/Sitters/";
                    break;
                case "children":
                case "childrens":
                    folder = "~/Images/Children/";
                    break;
                default:
                    folder = "~/Images/";
                    break;
            }

            string path = _mapPath(folder + filename);

            // Never substitute another person's stock/default photograph when a file is missing.
            if (!File.Exists(path))
            {
                return new ImageFileResult { IsValid = true, Exists = false };
            }

            string ext = Path.GetExtension(path)?.ToLowerInvariant();
            string mimeType = "image/jpeg";
            if (ext == ".png") mimeType = "image/png";
            else if (ext == ".gif") mimeType = "image/gif";
            else if (ext == ".webp") mimeType = "image/webp";
            else if (ext == ".svg") mimeType = "image/svg+xml";

            return new ImageFileResult
            {
                IsValid = true,
                Exists = true,
                FilePath = path,
                MimeType = mimeType
            };
        }

        public string UploadProfilePicture(HttpPostedFile file, string role)
        {
            if (file == null)
                throw new ArgumentException("No file provided.");
            return UploadProfilePicture(new HttpPostedFileWrapper(file), role);
        }

        public string UploadProfilePicture(HttpPostedFileBase file, string role)
        {
            if (file == null || file.ContentLength == 0)
                throw new ArgumentException("No file provided.");
            if (file.ContentLength > 5 * 1024 * 1024)
                throw new ArgumentException("File too large (max 5 MB).");

            var ext = Path.GetExtension(file.FileName)?.ToLowerInvariant();
            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png")
                throw new ArgumentException("Only .jpg, .jpeg, .png allowed.");

            // Role claim values are the UserRole enum names ("Parent" / "Sitter") — see SessionAuthorizeAttribute.
            var isParent = string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase);
            var isSitter = string.Equals(role, "Sitter", StringComparison.OrdinalIgnoreCase);
            if (!isParent && !isSitter)
                throw new ArgumentException("Unrecognized role for profile picture upload.");

            var subfolder = isParent ? "Parents" : "Sitters";
            var fileName = Guid.NewGuid().ToString() + ext;
            var relativePath = subfolder + "/" + fileName;

            var virtualFolder = isParent ? "~/Images/Parents/" : "~/Images/Sitters/";
            var physicalFolder = _mapPath(virtualFolder);
            Directory.CreateDirectory(physicalFolder);
            file.SaveAs(Path.Combine(physicalFolder, fileName));

            return relativePath;
        }
    }
}
