using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;

namespace SVN.Core
{
    public static class SVNRevisionHistoryParser
    {
        public static List<SVNRevisionNode> Parse(string xml, Action<string> logError = null)
        {
            var result = new List<SVNRevisionNode>();
            if (string.IsNullOrWhiteSpace(xml))
                return result;

            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml);
            }
            catch (Exception ex)
            {
                logError?.Invoke($"[SVN History] Failed to parse svn log XML: {ex.Message}");
                return result;
            }

            var seenRevisions = new HashSet<long>();

            foreach (var entry in doc.Descendants("logentry"))
            {
                if (!long.TryParse(entry.Attribute("revision")?.Value,
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out long revision))
                    continue;

                if (!seenRevisions.Add(revision))
                    continue;

                var node = new SVNRevisionNode
                {
                    Revision = revision,
                    Author = entry.Element("author")?.Value?.Trim() ?? string.Empty,
                    Date = entry.Element("date")?.Value?.Trim() ?? string.Empty,
                    Message = entry.Element("msg")?.Value ?? string.Empty,
                    ChangedPaths = new List<string>()
                };

                var pathsElement = entry.Element("paths");
                if (pathsElement != null)
                {
                    foreach (var pathElement in pathsElement.Elements("path"))
                    {
                        string path = pathElement.Value?.Trim();
                        if (string.IsNullOrEmpty(path))
                            continue;

                        string action = pathElement.Attribute("action")?.Value;
                        if (string.IsNullOrEmpty(action))
                            action = "M";

                        node.ChangedPaths.Add(action + " " + path);

                        string copyFromPath = pathElement.Attribute("copyfrom-path")?.Value;
                        if (!string.IsNullOrEmpty(copyFromPath) &&
                            string.IsNullOrEmpty(node.CopyFromPath) &&
                            IsBranchOrTagRoot(path))
                        {
                            node.CopyFromPath = copyFromPath;
                            if (long.TryParse(pathElement.Attribute("copyfrom-rev")?.Value,
                                    NumberStyles.Integer, CultureInfo.InvariantCulture, out long copyRev))
                                node.CopyFromRev = copyRev;
                        }

                        bool propMods = string.Equals(
                            pathElement.Attribute("prop-mods")?.Value, "true",
                            StringComparison.OrdinalIgnoreCase);

                        if (propMods && (path == "/" || path == "/trunk" ||
                                         path.EndsWith("/trunk", StringComparison.Ordinal) ||
                                         IsBranchOrTagRoot(path)))
                        {
                            node.HasMergeInfoChange = true;
                        }
                    }
                }

                result.Add(node);
            }

            result.Sort((a, b) => a.Revision.CompareTo(b.Revision));
            return result;
        }

        private static bool IsBranchOrTagRoot(string path)
        {
            var segments = path.Trim('/').Split('/');
            if (segments.Length < 2)
                return false;

            string parent = segments[segments.Length - 2];
            return parent == "branches" || parent == "tags";
        }
    }
}