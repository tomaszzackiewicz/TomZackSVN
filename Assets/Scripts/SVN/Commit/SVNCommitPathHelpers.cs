using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace SVN.Core
{
    public static class SVNCommitPathHelpers
    {
        public const string DisplayStatuses = "MADR?!C~";
        public const string PreProcessStatuses = "MADR?!";

        private const double BytesConversionFactor = 1024.0;

        private static readonly Regex SanitizeMessageRegex =
            new(@"[\uFEFF\u200B-\u200D\u202A-\u202E\u2060-\u2069\x00-\x08\x0B\x0C\x0E-\x1F\x7F-\x9F]", RegexOptions.Compiled);

        public static string QuoteSvnArg(string value) =>
            $"\"{SVNShared.EscapeSvnArg(value ?? string.Empty)}\"";

        public static string MakeRelative(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return null;

            string cleanRoot = NormalizeLexicalPath(root);
            string cleanPath = NormalizeLexicalPath(path);
            if (cleanRoot == null || cleanPath == null) return null;

            if (string.Equals(cleanPath, cleanRoot, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string rootWithSlash = cleanRoot.EndsWith("/", StringComparison.Ordinal)
                ? cleanRoot
                : cleanRoot + "/";
            if (cleanPath.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase))
                return cleanPath.Substring(rootWithSlash.Length);

            return null;
        }

        public static string FormatPathForSvn(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            string trimmed = path.Trim().Trim('"', '\'');
            if (trimmed.Contains("://"))
                return trimmed.Replace('\\', '/');

            return NormalizeLexicalPath(trimmed);
        }

        public static string ResolvePhysicalPath(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            string normalized = path.Trim().Trim('"', '\'')
                                    .Replace('/', Path.DirectorySeparatorChar)
                                    .Replace('\\', Path.DirectorySeparatorChar);

            if (Path.IsPathRooted(normalized))
            {
                try { return Path.GetFullPath(normalized); }
                catch { return null; }
            }

            if (string.IsNullOrWhiteSpace(root))
                return null;

            try
            {
                string rootNative = root.Trim().Trim('"', '\'')
                                        .Replace('/', Path.DirectorySeparatorChar)
                                        .Replace('\\', Path.DirectorySeparatorChar);

                // Root wzgledny rozwiazalby sie wzgledem CWD procesu Unity,
                // a nie working copy. Taki root to blad wywolujacego.
                if (!Path.IsPathRooted(rootNative))
                    return null;

                string combined = Path.Combine(rootNative, normalized);
                return Path.GetFullPath(combined);
            }
            catch
            {
                return null;
            }
        }

        public static bool StatusIn(string status, string set) =>
            !string.IsNullOrEmpty(status) &&
            !string.IsNullOrEmpty(set) &&
            set.IndexOf(status[0]) >= 0;

        public static string SanitizeCommitMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return string.Empty;

            string cleaned = SanitizeMessageRegex.Replace(message, string.Empty)
                                                 .Replace("\r\n", "\n")
                                                 .Replace('\r', '\n');
            return cleaned.Trim();
        }

        public static string FormatCommitSize(long bytes) =>
            FormatSize(bytes, "0 B");

        public static string FormatBytes(long bytes) =>
            FormatSize(bytes, "n/a");

        private static string FormatSize(long bytes, string negativeText)
        {
            if (bytes < 0) return negativeText;
            if (bytes == 0) return "0 B";

            string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int order = 0;

            while (size >= BytesConversionFactor && order < suffixes.Length - 1)
            {
                order++;
                size /= BytesConversionFactor;
            }

            // 1048575 B to 1023.999 KB, co format 0.## pokazalby jako 1024 KB.
            if (size >= 1023.995 && order < suffixes.Length - 1)
            {
                order++;
                size /= BytesConversionFactor;
            }

            return $"{size:0.##} {suffixes[order]}";
        }

        public static string NormalizeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return string.Empty;
            string normalized = NormalizeLexicalPath(root);
            return normalized ?? string.Empty;
        }

        public static string NormalizeRelativeTarget(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            string trimmed = path.Trim().Trim('"', '\'').Replace('\\', '/');

            // Sciezka absolutna dyskowa/UNC nie jest targetem wzglednym.
            // Pojedynczy leading slash zostaje jako legacy repo-relative.
            if (IsDriveRooted(trimmed) || trimmed.StartsWith("//", StringComparison.Ordinal))
                return null;

            string normalized = NormalizeLexicalPath(trimmed.TrimStart('/'));
            if (string.IsNullOrEmpty(normalized) || normalized == ".")
                return null;
            if (normalized == ".." || normalized.StartsWith("../", StringComparison.Ordinal))
                return null;

            return normalized;
        }

        public static string NormalizeForCompare(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return string.Empty;
            return NormalizeLexicalPath(fullPath) ?? string.Empty;
        }

        public static void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            string clean = path.Trim().Trim('"', '\'');
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!File.Exists(clean)) return;
                    File.SetAttributes(clean, FileAttributes.Normal);
                    File.Delete(clean);
                    return;
                }
                catch
                {
                    if (attempt < 2)
                        Thread.Sleep(25);
                }
            }
        }

        // ================= NORMALIZACJA LEKSYKALNA =================

        private static bool IsDriveRooted(string path) =>
            path.Length >= 3 &&
            char.IsLetter(path[0]) &&
            path[1] == ':' &&
            path[2] == '/';

        private static string NormalizeLexicalPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            string p = path.Trim().Trim('"', '\'').Replace('\\', '/');
            if (p.Length == 0) return null;

            string prefix = "";
            bool rooted = false;

            if (p.StartsWith("//", StringComparison.Ordinal))
            {
                prefix = "//";
                rooted = true;
                p = p.TrimStart('/');
            }
            else if (IsDriveRooted(p))
            {
                prefix = p.Substring(0, 2); // "E:"; slash dolozy join
                rooted = true;
                p = p.Substring(3);
            }
            else if (p.StartsWith("/", StringComparison.Ordinal))
            {
                prefix = "/";
                rooted = true;
                p = p.TrimStart('/');
            }
            else if (p.Length == 2 && char.IsLetter(p[0]) && p[1] == ':')
            {
                // Sam "E:" traktujemy jak root dysku, zgodnie z dotychczasowym
                // NormalizeRoot("E:/") -> "E:".
                return p;
            }

            var segments = new List<string>();
            foreach (string segment in p.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                    continue;

                if (segment == "..")
                {
                    if (segments.Count > 0 && segments[segments.Count - 1] != "..")
                        segments.RemoveAt(segments.Count - 1);
                    else if (!rooted)
                        segments.Add("..");
                    // rooted: ".." ponad root jest odcinane jak w GetFullPath
                    continue;
                }

                segments.Add(segment);
            }

            string joined = string.Join("/", segments);

            if (prefix == "//")
                return joined.Length == 0 ? "//" : "//" + joined;
            if (prefix == "/")
                return joined.Length == 0 ? "/" : "/" + joined;
            if (prefix.Length == 2)
                return joined.Length == 0 ? prefix : prefix + "/" + joined;

            return joined.Length == 0 ? "." : joined;
        }
    }
}
