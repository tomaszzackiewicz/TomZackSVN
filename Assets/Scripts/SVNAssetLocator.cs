using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;

namespace SVN.Core
{
    public static class SVNAssetLocator
    {
        private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

        private static readonly Regex PrefixedRevisionRegex = new Regex(
            @"\b(?:revision|rev)\s*[:=]?\s*(\d+)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex PlainRevisionRegex = new Regex(
            @"^\s*r?(\d+)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            RegexTimeout);

        private static readonly Regex UrlUserRegex = new Regex(
            @"://([^@/]+)@",
            RegexOptions.Compiled,
            RegexTimeout);

        public static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return path.Replace('\\', '/').Trim();
        }

        public static bool IsWorkingCopy(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            try
            {
                return Directory.Exists(Path.Combine(path.Trim(), ".svn"));
            }
            catch
            {
                return false;
            }
        }

        public static bool IsInsideWorkingCopy(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            try
            {
                string cur = Path.GetFullPath(path.Trim())
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                while (!string.IsNullOrEmpty(cur))
                {
                    if (Directory.Exists(Path.Combine(cur, ".svn")))
                        return true;

                    DirectoryInfo parent = Directory.GetParent(cur);
                    if (parent == null) break;
                    cur = parent.FullName;
                }
            }
            catch
            {
                // Ignoruj niepoprawne ścieżki lub brak uprawnień.
            }

            return false;
        }

        public static string GetRepoRoot(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;

            string trimmed = url.Trim().TrimEnd('/');
            if (trimmed.Length == 0) return string.Empty;

            int cut = int.MaxValue;

            int trunkIdx = IndexOfStructureMarker(trimmed, "/trunk");
            if (trunkIdx >= 0 && trunkIdx < cut) cut = trunkIdx;

            int branchesIdx = IndexOfStructureMarker(trimmed, "/branches");
            if (branchesIdx >= 0 && branchesIdx < cut) cut = branchesIdx;

            int tagsIdx = IndexOfStructureMarker(trimmed, "/tags");
            if (tagsIdx >= 0 && tagsIdx < cut) cut = tagsIdx;

            return cut == int.MaxValue ? trimmed : trimmed.Substring(0, cut);
        }

        private static int IndexOfStructureMarker(string url, string marker)
        {
            int searchFrom = 0;
            while (true)
            {
                int idx = url.IndexOf(marker, searchFrom, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return -1;

                int after = idx + marker.Length;
                if (after >= url.Length || url[after] == '/')
                    return idx;

                searchFrom = idx + 1;
            }
        }

        public static string ParseRevision(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;

            try
            {
                // 1. Priorytet ma jawny prefiks ("revision 5", "rev: 5", "revision=5").
                Match prefixed = PrefixedRevisionRegex.Match(input);
                if (prefixed.Success) return prefixed.Groups[1].Value;

                // 2. Fallback: sam numer (np. "123" lub "r123").
                Match plain = PlainRevisionRegex.Match(input);
                if (plain.Success) return plain.Groups[1].Value;
            }
            catch (RegexMatchTimeoutException)
            {
                return string.Empty;
            }

            return string.Empty;
        }

        public static string ExtractUserFromUrl(string xmlOutput)
        {
            if (string.IsNullOrWhiteSpace(xmlOutput)) return null;

            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    IgnoreProcessingInstructions = true
                };

                using var stringReader = new StringReader(xmlOutput);
                using XmlReader reader = XmlReader.Create(stringReader, settings);

                var doc = new XmlDocument { XmlResolver = null };
                doc.Load(reader);

                XmlNode urlNode = doc.SelectSingleNode("//url");
                if (urlNode != null)
                {
                    string fullUrl = urlNode.InnerText;
                    if (!string.IsNullOrWhiteSpace(fullUrl))
                    {
                        Match match = UrlUserRegex.Match(fullUrl);
                        if (match.Success) return match.Groups[1].Value.Trim();
                    }
                }
            }
            catch (Exception e)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    try { SVNLogBridge.LogError($"[AssetLocator] XML Parse error: {e.Message}"); }
                    catch { }
                }
            }

            return null;
        }
    }
}
