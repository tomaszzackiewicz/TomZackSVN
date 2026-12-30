using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;

namespace SVN.Core
{
    /// <summary>
    /// Revision list/range parsing and formatting.
    /// Handles mergeinfo output (r10, r10-12), stored snapshot lists,
    /// cherry-pick input expansion and cherry-pick log XML preview.
    /// </summary>
    internal static class SvnMergeRevisionParser
    {
        internal static List<SvnRevisionRange> ParseRevisionRanges(string raw)
        {
            var ranges = new List<SvnRevisionRange>();

            if (string.IsNullOrWhiteSpace(raw))
                return ranges;

            // Mergeinfo --show-revs prints one item per line, but accepting
            // comma/semicolon/space separated tokens makes stored or wrapped
            // output parse the same way instead of failing as "none".
            string[] tokens = raw.Split(
                new[] { '\r', '\n', ',', ';', ' ', '\t' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawToken in tokens)
            {
                string token = rawToken.Trim();

                // Non-inheritable mergeinfo marker.
                if (token.EndsWith("*", StringComparison.Ordinal))
                    token = token.Substring(0, token.Length - 1);

                if (token.Length == 0)
                    return new List<SvnRevisionRange>();

                int separator = FindRangeSeparator(token);

                if (separator > 0)
                {
                    string left = token.Substring(0, separator);
                    string right = token.Substring(separator + 1);

                    if (!TryParseRevision(left, out long start) ||
                        !TryParseRevision(right, out long end) ||
                        end < start)
                    {
                        return new List<SvnRevisionRange>();
                    }

                    ranges.Add(new SvnRevisionRange(start, end));
                }
                else
                {
                    if (!TryParseRevision(token, out long revision))
                        return new List<SvnRevisionRange>();

                    ranges.Add(new SvnRevisionRange(revision, revision));
                }
            }

            return NormalizeRanges(ranges);
        }

        private static int FindRangeSeparator(string token)
        {
            // Revision tokens are [r]digits, optionally [r]digits[-:][r]digits.
            // The first '-' or ':' after at least one digit is the separator.
            for (int i = 1; i < token.Length; i++)
            {
                if (token[i] == '-' || token[i] == ':')
                    return i;
            }

            return -1;
        }

        private static bool TryParseRevision(string raw, out long revision)
        {
            revision = 0;

            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string value = raw.Trim();

            // Exactly one optional r/R prefix: "r10" is valid, "rrr10" is not.
            if (value.Length > 1 &&
                (value[0] == 'r' || value[0] == 'R') &&
                char.IsDigit(value[1]))
            {
                value = value.Substring(1);
            }

            if (value.Length == 0)
                return false;

            foreach (char c in value)
            {
                if (!char.IsDigit(c))
                    return false;
            }

            return long.TryParse(value, out revision) && revision > 0;
        }

        private static List<SvnRevisionRange> NormalizeRanges(
            List<SvnRevisionRange> ranges)
        {
            var result = new List<SvnRevisionRange>();

            if (ranges == null || ranges.Count == 0)
                return result;

            List<SvnRevisionRange> sorted = ranges
                .Where(range => range != null && range.IsValid)
                .OrderBy(range => range.Start)
                .ThenBy(range => range.End)
                .ToList();

            foreach (SvnRevisionRange range in sorted)
            {
                if (result.Count == 0)
                {
                    result.Add(new SvnRevisionRange(range.Start, range.End));
                    continue;
                }

                SvnRevisionRange last = result[result.Count - 1];

                // Merge overlapping and adjacent ranges so counts and
                // summaries never double-count the same revision.
                bool overlapsOrAdjacent =
                    range.Start <= last.End ||
                    (last.End < long.MaxValue && range.Start == last.End + 1);

                if (overlapsOrAdjacent)
                {
                    if (range.End > last.End)
                        last.End = range.End;
                }
                else
                {
                    result.Add(new SvnRevisionRange(range.Start, range.End));
                }
            }

            return result;
        }

        internal static bool RevisionRangesContain(
            List<SvnRevisionRange> ranges,
            long revision)
        {
            if (ranges == null || revision <= 0)
                return false;

            foreach (SvnRevisionRange range in ranges)
            {
                if (range != null &&
                    range.IsValid &&
                    revision >= range.Start &&
                    revision <= range.End)
                {
                    return true;
                }
            }

            return false;
        }

        internal static long CountRevisions(string output)
        {
            long total = 0;

            foreach (SvnRevisionRange range in ParseRevisionRanges(output))
            {
                long count = range.Count;

                if (count > long.MaxValue - total)
                    return long.MaxValue;

                total += count;
            }

            return total;
        }

        /// <summary>
        /// Expands mergeinfo ranges, but only up to maxRevisions.
        /// Returns empty when the eligible set is larger than the cap;
        /// callers use CountRevisions to tell "none" from "too many".
        /// </summary>
        internal static List<long> ParseRevisionList(string raw, int maxRevisions)
        {
            var revisions = new List<long>();

            if (maxRevisions <= 0)
                return revisions;

            List<SvnRevisionRange> ranges = ParseRevisionRanges(raw);
            long total = 0;

            foreach (SvnRevisionRange range in ranges)
            {
                total += range.Count;

                if (total > maxRevisions)
                    return new List<long>();
            }

            foreach (SvnRevisionRange range in ranges)
            {
                for (long revision = range.Start; revision <= range.End; revision++)
                {
                    revisions.Add(revision);

                    if (revision == long.MaxValue)
                        break;
                }
            }

            revisions.Sort();
            return revisions;
        }

        internal static List<long> ParseStoredRevisionList(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new List<long>();

            string[] items = raw.Split(
                new[] { ',', ';', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            // Snapshot lists are generated from at most MaxUndoListRevisions
            // unique revisions. A much larger stored list is corrupt/hostile;
            // fail closed instead of expanding it.
            if (items.Length > SvnMergeLimits.MaxUndoListRevisions)
                return new List<long>();

            var revisions = new List<long>();

            foreach (string item in items)
            {
                if (!TryParseRevision(item, out long revision))
                    return new List<long>();

                revisions.Add(revision);
            }

            return revisions.Distinct().OrderBy(revision => revision).ToList();
        }

        internal static string FormatRevisionSummary(List<long> revisions)
        {
            if (revisions == null || revisions.Count == 0)
                return "(none)";

            List<long> normalized = revisions
                .Where(revision => revision > 0)
                .Distinct()
                .OrderBy(revision => revision)
                .ToList();

            if (normalized.Count == 0)
                return "(none)";

            if (normalized.Count <= 20)
                return string.Join(", ", normalized.Select(revision => "r" + revision));

            return
                $"r{normalized[0]}..r{normalized[normalized.Count - 1]} " +
                $"({normalized.Count} revisions)";
        }

        internal static string FormatMergeInfoSummary(string raw)
        {
            List<SvnRevisionRange> ranges = ParseRevisionRanges(raw);

            if (ranges.Count == 0)
                return "(none)";

            long total = 0;

            foreach (SvnRevisionRange range in ranges)
            {
                if (range.Count > long.MaxValue - total)
                {
                    total = long.MaxValue;
                    break;
                }

                total += range.Count;
            }

            if (ranges.Count <= 12)
            {
                return string.Join(
                    ", ",
                    ranges.Select(range => range.Start == range.End
                        ? "r" + range.Start
                        : $"r{range.Start}-r{range.End}"));
            }

            return
                $"r{ranges[0].Start}..r{ranges[ranges.Count - 1].End} " +
                $"({total} revisions in {ranges.Count} ranges)";
        }

        /// <summary>
        /// Expands SvnRevisionRangeParser items into a sorted unique list.
        /// The parser item type is intentionally not referenced directly:
        /// Start/End/IsRange (or Revision) are read by reflection so this
        /// class does not depend on the parser's exact DTO shape.
        /// </summary>
        internal static bool TryExpandRevisionItems<T>(
            IEnumerable<T> items,
            out List<long> revisions,
            out string error)
        {
            revisions = new List<long>();
            error = null;

            if (items == null)
            {
                error = "No revisions specified.";
                return false;
            }

            var unique = new HashSet<long>();
            var memberCache = new Dictionary<Type,
                (List<Func<object, long?>> getStarts,
                 List<Func<object, long?>> getEnds,
                 List<Func<object, bool?>> getIsRanges)>();

            foreach (T item in items)
            {
                if (item == null)
                {
                    error = "Invalid revision item.";
                    return false;
                }

                if (item is long longValue)
                {
                    if (!TryAddRevision(longValue, revisions, unique, out error))
                        return false;

                    continue;
                }

                if (item is int intValue)
                {
                    if (!TryAddRevision(intValue, revisions, unique, out error))
                        return false;

                    continue;
                }

                if (item is string textValue)
                {
                    if (!TryExpandTextItem(textValue, revisions, unique, out error))
                        return false;

                    continue;
                }

                if (item is SvnRevisionRange knownRange)
                {
                    if (!knownRange.IsValid)
                    {
                        error = "Invalid revision range.";
                        return false;
                    }

                    if (!TryAddRange(
                            knownRange.Start,
                            knownRange.End,
                            revisions,
                            unique,
                            out error))
                    {
                        return false;
                    }

                    continue;
                }

                Type itemType = item.GetType();

                if (!memberCache.TryGetValue(itemType, out var accessors))
                {
                    accessors = BuildRevisionAccessors(itemType);
                    memberCache[itemType] = accessors;
                }

                long? startOpt = FirstValue(accessors.getStarts, item);

                if (!startOpt.HasValue || startOpt.Value <= 0)
                {
                    error = "Invalid revision item.";
                    return false;
                }

                long start = startOpt.Value;
                long? endOpt = FirstValue(accessors.getEnds, item);
                bool? isRangeOpt = FirstValue(accessors.getIsRanges, item);

                bool isRange =
                    isRangeOpt == true ||
                    (endOpt.HasValue && endOpt.Value != start);

                if (!isRange)
                {
                    if (!TryAddRevision(start, revisions, unique, out error))
                        return false;

                    continue;
                }

                if (!endOpt.HasValue)
                {
                    error = "Invalid revision range.";
                    return false;
                }

                if (!TryAddRange(start, endOpt.Value, revisions, unique, out error))
                    return false;
            }

            if (revisions.Count == 0)
            {
                error = "No valid revisions specified.";
                return false;
            }

            revisions.Sort();
            return true;
        }

        private static long? FirstValue(
            List<Func<object, long?>> accessors,
            object item)
        {
            if (accessors == null)
                return null;

            foreach (Func<object, long?> accessor in accessors)
            {
                try
                {
                    long? value = accessor?.Invoke(item);

                    if (value.HasValue)
                        return value;
                }
                catch
                {
                    // Try the next candidate member name.
                }
            }

            return null;
        }

        private static bool? FirstValue(
            List<Func<object, bool?>> accessors,
            object item)
        {
            if (accessors == null)
                return null;

            foreach (Func<object, bool?> accessor in accessors)
            {
                try
                {
                    bool? value = accessor?.Invoke(item);

                    if (value.HasValue)
                        return value;
                }
                catch
                {
                    // Try the next candidate member name.
                }
            }

            return null;
        }

        private static bool TryExpandTextItem(
            string textValue,
            List<long> revisions,
            HashSet<long> unique,
            out string error)
        {
            error = null;

            string trimmed = (textValue ?? string.Empty).Trim();

            if (trimmed.Length == 0)
            {
                error = "Invalid revision item.";
                return false;
            }

            // Accept one token here; comma lists are split by the input
            // parser before this point, but tolerate them anyway.
            if (trimmed.IndexOf(',') >= 0 || trimmed.IndexOf(';') >= 0)
            {
                foreach (string part in trimmed.Split(
                             new[] { ',', ';' },
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!TryExpandTextItem(part, revisions, unique, out error))
                        return false;
                }

                return true;
            }

            int separator = FindRangeSeparator(trimmed);

            if (separator > 0)
            {
                string left = trimmed.Substring(0, separator).Trim();
                string right = trimmed.Substring(separator + 1).Trim();

                if (!TryParseRevision(left, out long rangeStart) ||
                    !TryParseRevision(right, out long rangeEnd))
                {
                    error = $"Invalid revision range '{trimmed}'.";
                    return false;
                }

                return TryAddRange(rangeStart, rangeEnd, revisions, unique, out error);
            }

            if (!TryParseRevision(trimmed, out long single))
            {
                error = $"Invalid revision '{trimmed}'.";
                return false;
            }

            return TryAddRevision(single, revisions, unique, out error);
        }

        private static bool TryAddRange(
            long start,
            long end,
            List<long> revisions,
            HashSet<long> unique,
            out string error)
        {
            error = null;

            if (start <= 0 || end < start)
            {
                error = $"Invalid revision range r{start}-r{end}.";
                return false;
            }

            long rangeCount = end - start + 1;

            if (rangeCount > SvnMergeLimits.MaxUndoListRevisions)
            {
                error =
                    $"Revision range r{start}-r{end} exceeds " +
                    $"{SvnMergeLimits.MaxUndoListRevisions} revisions.";
                return false;
            }

            for (long revision = start; revision <= end; revision++)
            {
                if (!TryAddRevision(revision, revisions, unique, out error))
                    return false;

                if (revision == long.MaxValue)
                    break;
            }

            return true;
        }

        private static bool TryAddRevision(
            long revision,
            List<long> revisions,
            HashSet<long> unique,
            out string error)
        {
            error = null;

            if (revision <= 0)
            {
                error = $"Invalid revision r{revision}.";
                return false;
            }

            if (unique.Contains(revision))
                return true;

            if (revisions.Count >= SvnMergeLimits.MaxUndoListRevisions)
            {
                error =
                    $"Too many revisions selected. Limit is " +
                    $"{SvnMergeLimits.MaxUndoListRevisions} per cherry-pick.";
                return false;
            }

            unique.Add(revision);
            revisions.Add(revision);
            return true;
        }

        private static (List<Func<object, long?>> getStarts,
                        List<Func<object, long?>> getEnds,
                        List<Func<object, bool?>> getIsRanges)
            BuildRevisionAccessors(Type type)
        {
            List<Func<object, long?>> getStarts = CreateLongAccessors(
                type,
                new[] { "Start", "StartRevision", "From", "Item1", "Revision" });

            List<Func<object, long?>> getEnds = CreateLongAccessors(
                type,
                new[] { "End", "EndRevision", "To", "Item2" });

            List<Func<object, bool?>> getIsRanges = CreateBoolAccessors(
                type,
                new[] { "IsRange" });

            return (getStarts, getEnds, getIsRanges);
        }

        private static List<Func<object, long?>> CreateLongAccessors(
            Type type,
            string[] names)
        {
            var accessors = new List<Func<object, long?>>();

            if (type == null || names == null)
                return accessors;

            foreach (string name in names)
            {
                PropertyInfo property = GetReadableProperty(type, name);

                if (property != null)
                {
                    PropertyInfo captured = property;
                    accessors.Add(obj =>
                    {
                        try
                        {
                            return ConvertToRevision(captured.GetValue(obj, null));
                        }
                        catch
                        {
                            return null;
                        }
                    });
                    continue;
                }

                FieldInfo field = type.GetField(name);

                if (field != null)
                {
                    FieldInfo captured = field;
                    accessors.Add(obj =>
                    {
                        try
                        {
                            return ConvertToRevision(captured.GetValue(obj));
                        }
                        catch
                        {
                            return null;
                        }
                    });
                }
            }

            return accessors;
        }

        private static List<Func<object, bool?>> CreateBoolAccessors(
            Type type,
            string[] names)
        {
            var accessors = new List<Func<object, bool?>>();

            if (type == null || names == null)
                return accessors;

            foreach (string name in names)
            {
                PropertyInfo property = GetReadableProperty(type, name);

                if (property != null)
                {
                    PropertyInfo captured = property;
                    accessors.Add(obj =>
                    {
                        try
                        {
                            return captured.GetValue(obj, null) is bool b
                                ? b
                                : (bool?)null;
                        }
                        catch
                        {
                            return null;
                        }
                    });
                    continue;
                }

                FieldInfo field = type.GetField(name);

                if (field != null)
                {
                    FieldInfo captured = field;
                    accessors.Add(obj =>
                    {
                        try
                        {
                            return captured.GetValue(obj) is bool b
                                ? b
                                : (bool?)null;
                        }
                        catch
                        {
                            return null;
                        }
                    });
                }
            }

            return accessors;
        }

        private static PropertyInfo GetReadableProperty(Type type, string name)
        {
            try
            {
                PropertyInfo property = type.GetProperty(name);

                if (property != null &&
                    property.CanRead &&
                    property.GetIndexParameters().Length == 0)
                {
                    return property;
                }
            }
            catch (AmbiguousMatchException)
            {
            }

            return null;
        }

        private static long? ConvertToRevision(object raw)
        {
            if (raw == null || raw is bool)
                return null;

            if (raw is string text)
                return TryParseRevision(text, out long parsed) ? parsed : (long?)null;

            if (raw is byte byteValue)
                return byteValue;

            if (raw is sbyte sbyteValue)
                return sbyteValue;

            if (raw is short shortValue)
                return shortValue;

            if (raw is ushort ushortValue)
                return ushortValue;

            if (raw is int intValue)
                return intValue;

            if (raw is uint uintValue)
                return uintValue;

            if (raw is long longValue)
                return longValue;

            if (raw is ulong ulongValue)
                return ulongValue <= long.MaxValue ? (long)ulongValue : (long?)null;

            if (raw is decimal decimalValue)
            {
                return decimalValue == decimal.Truncate(decimalValue) &&
                       decimalValue >= long.MinValue &&
                       decimalValue <= long.MaxValue
                    ? (long)decimalValue
                    : (long?)null;
            }

            // Reject float/double/DateTime/etc. instead of rounding
            // them into a guessed revision.
            return null;
        }

        internal static HashSet<long> ParseLogEntryRevisions(string xmlOutput)
        {
            var revisions = new HashSet<long>();

            XmlDocument document = LoadXmlDocument(xmlOutput);

            if (document == null)
                return revisions;

            XmlNodeList logEntries = document.SelectNodes("descendant::logentry");

            if (logEntries == null)
                return revisions;

            foreach (XmlNode logEntry in logEntries)
            {
                if (TryParseRevision(
                        logEntry.Attributes?["revision"]?.Value,
                        out long revision))
                {
                    revisions.Add(revision);
                }
            }

            return revisions;
        }

        internal static SVNMerge.MergeFileResult ParseCherryPickLogXml(
            string xmlOutput,
            string sourcePathPrefix,
            out string message)
        {
            SVNMerge.MergeFileResult result = new SVNMerge.MergeFileResult();
            result.Files ??= new List<SVNMerge.MergeFileInfo>();
            result.SkippedPaths ??= new List<string>();
            message = "N/A";

            if (string.IsNullOrWhiteSpace(xmlOutput))
                return result;

            string prefix = NormalizeRepoPathPrefix(sourcePathPrefix);

            // Without a known source prefix we cannot tell which changed
            // paths belong to the selected source. Fail closed: validation
            // treats an empty preview as invalid.
            if (prefix.Length == 0)
            {
                message = "Source path prefix unavailable.";
                return result;
            }

            XmlDocument document = LoadXmlDocument(xmlOutput);

            if (document == null)
                return result;

            XmlNodeList logEntries = document.SelectNodes("descendant::logentry");

            if (logEntries == null)
                return result;

            List<string> messages = new List<string>();

            // SVN repository paths are case-sensitive.
            HashSet<string> seenPaths = new HashSet<string>(StringComparer.Ordinal);

            foreach (XmlNode logEntry in logEntries)
            {
                string entryMessage = logEntry.SelectSingleNode("msg")?.InnerText?.Trim();

                if (!string.IsNullOrWhiteSpace(entryMessage))
                    messages.Add(entryMessage);

                XmlNodeList pathNodes = logEntry.SelectNodes("paths/path");

                if (pathNodes == null || pathNodes.Count == 0)
                    pathNodes = logEntry.SelectNodes("descendant::path");

                if (pathNodes == null)
                    continue;

                foreach (XmlNode pathNode in pathNodes)
                {
                    string action = pathNode.Attributes?["action"]?.Value;
                    char state = string.IsNullOrWhiteSpace(action)
                        ? 'M'
                        : char.ToUpperInvariant(action.Trim()[0]);

                    if (state != 'A' && state != 'D' && state != 'M' && state != 'R')
                        continue;

                    string filePath = pathNode.InnerText?.Trim() ?? string.Empty;

                    if (filePath.Length == 0)
                        continue;

                    string relativePath;

                    if (filePath.Equals(prefix, StringComparison.Ordinal))
                    {
                        relativePath = ". (Root / Property Change)";
                    }
                    else if (filePath.StartsWith(
                                 prefix + "/",
                                 StringComparison.Ordinal))
                    {
                        relativePath = filePath.Substring(prefix.Length + 1);
                    }
                    else
                    {
                        // Changed path outside the selected source.
                        // svn log -v lists the whole revision; those paths
                        // must not make this cherry-pick look valid.
                        continue;
                    }

                    string key = $"{state}:{relativePath}";

                    if (!seenPaths.Add(key))
                        continue;

                    result.Files.Add(
                        new SVNMerge.MergeFileInfo
                        {
                            Path = relativePath,
                            State = state
                        });
                }
            }

            message = messages.Count > 0
                ? Truncate(string.Join(" | ", messages), 4000)
                : "No commit message provided.";

            result.RealChanges = result.Files.Count;
            result.Added = result.Files.Count(file => file.State == 'A');
            result.Updated = result.Files.Count(
                file => file.State == 'M' || file.State == 'R');
            result.Deleted = result.Files.Count(file => file.State == 'D');

            return result;
        }

        private static string NormalizeRepoPathPrefix(string sourcePathPrefix)
        {
            if (string.IsNullOrWhiteSpace(sourcePathPrefix))
                return string.Empty;

            string prefix = sourcePathPrefix.Trim().TrimEnd('/');

            if (prefix.Length == 0)
                return string.Empty;

            if (!prefix.StartsWith("/", StringComparison.Ordinal))
                prefix = "/" + prefix;

            return prefix;
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
                return value;

            return value.Substring(0, maxLength) + "...";
        }

        private static XmlDocument LoadXmlDocument(string xmlOutput)
        {
            string xml = ExtractXml(xmlOutput);

            if (string.IsNullOrWhiteSpace(xml))
                return null;

            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 100000000
                };

                using (var stringReader = new StringReader(xml))
                using (XmlReader reader = XmlReader.Create(stringReader, settings))
                {
                    var document = new XmlDocument { XmlResolver = null };
                    document.Load(reader);
                    return document;
                }
            }
            catch (XmlException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private static string ExtractXml(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            int start = output.IndexOf('<');

            if (start < 0)
                return string.Empty;

            int end = output.LastIndexOf('>');

            if (end <= start)
                return string.Empty;

            return output.Substring(start, end - start + 1);
        }
    }
}
