using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using static SVN.Core.SVNMerge;

namespace SVN.Core
{
    /// <summary>
    /// Parses svn merge/update notification output.
    ///
    /// Notification columns are:
    /// [0] content, [1] properties, [2] lock, [3] tree conflict.
    /// Example tree conflict: "   C Assets/Foo" (C in the 4th column).
    ///
    /// Summary conflict/skipped counts are used as a floor so entries
    /// that only appear in the summary are not lost.
    /// </summary>
    public static class SvnMergeOutputParser
    {
        private static readonly HashSet<char> ValidContentStates =
            new HashSet<char>("UADGRCM".ToCharArray());

        private static readonly HashSet<char> ValidPropertyStates =
            new HashSet<char>("UADGRCM".ToCharArray());

        // Four notification columns + separator + path.
        // "U    path"  content update
        // " U   path"  property update
        // "  B  path"  broken lock only
        // "   C path"  tree conflict
        // "!  C path"  missing + tree conflict
        private static readonly Regex MergeLineRegex =
            new Regex(
                @"^([ ADFGMCURE!~])([ ADFGMCUR])([ B])([ C])\s+(\S.*)$",
                RegexOptions.CultureInvariant);

        // Legacy/wrapped three-column tree-conflict shape: "  C  path".
        // Only the C form is accepted here, so normal four-column lines
        // are never reinterpreted.
        private static readonly Regex LegacyTreeConflictRegex =
            new Regex(
                @"^([ ADFGMCUR])([ ADFGMCUR])C\s+(\S.*)$",
                RegexOptions.CultureInvariant);

        private static readonly Regex ConflictSummaryRegex =
            new Regex(
                @"^(Text|Tree|Property)\s+conflicts\s*:\s*(\d+)",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex SkippedSummaryRegex =
            new Regex(
                @"^Skipped\s+paths\s*:\s*(\d+)",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public static MergeFileResult Parse(string output)
        {
            var result = new MergeFileResult();
            result.Files ??= new List<MergeFileInfo>();
            result.SkippedPaths ??= new List<string>();

            if (string.IsNullOrWhiteSpace(output))
                return result;

            int summaryConflicts = 0;
            int summarySkipped = 0;

            var seenChanges = new HashSet<string>(StringComparer.Ordinal);
            var seenConflicts = new HashSet<string>(StringComparer.Ordinal);
            var seenSkippedPaths = new HashSet<string>(StringComparer.Ordinal);

            string[] lines = output.Split(
                new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawLine in lines)
            {
                if (string.IsNullOrWhiteSpace(rawLine))
                    continue;

                string textLine = rawLine.Trim();

                // Anchored checks only: a changed file whose path contains
                // these phrases must still be parsed as a change.
                if (textLine.StartsWith(
                        "Already up to date",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (IsMergeInfoLine(textLine))
                {
                    result.MergeInfoUpdated = true;
                    continue;
                }

                if (textLine.StartsWith("---", StringComparison.Ordinal))
                    continue;

                Match summaryMatch = ConflictSummaryRegex.Match(textLine);

                if (summaryMatch.Success)
                {
                    if (int.TryParse(summaryMatch.Groups[2].Value, out int count))
                    {
                        summaryConflicts += count;

                        if (count > 0 &&
                            summaryMatch.Groups[1].Value.Equals(
                                "Tree",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            result.HasTreeConflicts = true;
                        }
                    }

                    continue;
                }

                Match skippedSummaryMatch = SkippedSummaryRegex.Match(textLine);

                if (skippedSummaryMatch.Success)
                {
                    if (int.TryParse(skippedSummaryMatch.Groups[1].Value, out int count))
                        summarySkipped += count;

                    continue;
                }

                if (textLine.StartsWith(
                        "Summary of conflicts",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryExtractSkippedPath(textLine, out string skippedPath))
                {
                    result.Skipped++;

                    if (!string.IsNullOrWhiteSpace(skippedPath) &&
                        seenSkippedPaths.Add(skippedPath))
                    {
                        result.SkippedPaths.Add(skippedPath);
                    }

                    continue;
                }

                if (TryParseNotificationLine(
                        rawLine,
                        out char contentState,
                        out char propertyState,
                        out bool isTreeConflict,
                        out string path))
                {
                    path = StripFromSuffix(path.Trim());

                    if (path.Length == 0)
                        continue;

                    if (isTreeConflict)
                    {
                        AddConflict(result, seenConflicts, path, isTreeConflict: true);
                        continue;
                    }

                    if (contentState == 'C' || propertyState == 'C')
                    {
                        AddConflict(result, seenConflicts, path, isTreeConflict: false);
                        continue;
                    }

                    // Missing/obstructed notification without a tree-conflict
                    // column is still not a clean update/merge result.
                    if (contentState == '!' || contentState == '~')
                    {
                        AddConflict(result, seenConflicts, path, isTreeConflict: false);
                        continue;
                    }

                    if (contentState == ' ' && propertyState == ' ')
                        continue;

                    // "E" = existed/obstructed add tolerated by update.
                    // It is not a change unless properties also changed.
                    if (contentState == 'E' && propertyState == ' ')
                        continue;

                    if (IsMergeInfoOnlyPath(path) &&
                        (propertyState != ' ' ||
                         contentState == 'U' ||
                         contentState == 'G'))
                    {
                        result.MergeInfoUpdated = true;
                        continue;
                    }

                    if (contentState == ' ' || contentState == 'E')
                    {
                        if (ValidPropertyStates.Contains(propertyState))
                            AddChange(result, seenChanges, propertyState, path);

                        continue;
                    }

                    if (!ValidContentStates.Contains(contentState))
                        continue;

                    AddChange(result, seenChanges, contentState, path);
                    continue;
                }

                if (textLine.StartsWith(
                        "Tree conflict",
                        StringComparison.OrdinalIgnoreCase))
                {
                    string conflictPath = ExtractPathFromConflictLine(textLine);

                    if (!string.IsNullOrWhiteSpace(conflictPath))
                    {
                        AddConflict(
                            result,
                            seenConflicts,
                            StripFromSuffix(conflictPath),
                            isTreeConflict: true);
                    }
                    else
                    {
                        result.HasTreeConflicts = true;
                    }
                }
            }

            if (summaryConflicts > result.Conflicts)
                result.Conflicts = summaryConflicts;

            if (summarySkipped > result.Skipped)
                result.Skipped = summarySkipped;

            return result;
        }

        private static bool TryParseNotificationLine(
            string rawLine,
            out char contentState,
            out char propertyState,
            out bool isTreeConflict,
            out string path)
        {
            contentState = ' ';
            propertyState = ' ';
            isTreeConflict = false;
            path = string.Empty;

            if (string.IsNullOrEmpty(rawLine))
                return false;

            Match match = MergeLineRegex.Match(rawLine);

            if (match.Success)
            {
                contentState = match.Groups[1].Value[0];
                propertyState = match.Groups[2].Value[0];
                // Group 3 is the lock column ('B' broken lock); it does not
                // by itself mean a content/property change or a conflict.
                isTreeConflict = match.Groups[4].Value[0] == 'C';
                path = match.Groups[5].Value;
                return true;
            }

            Match legacy = LegacyTreeConflictRegex.Match(rawLine);

            if (legacy.Success)
            {
                contentState = legacy.Groups[1].Value[0];
                propertyState = legacy.Groups[2].Value[0];
                isTreeConflict = true;
                path = legacy.Groups[3].Value;
                return true;
            }

            return false;
        }

        private static bool IsMergeInfoLine(string textLine)
        {
            string line = textLine.TrimStart('-', ' ').TrimStart();

            return line.StartsWith(
                       "Recording mergeinfo",
                       StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith(
                       "Recorded mergeinfo",
                       StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith(
                       "Eliding mergeinfo",
                       StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith(
                       "Elided mergeinfo",
                       StringComparison.OrdinalIgnoreCase);
        }

        private static void AddChange(
            MergeFileResult result,
            HashSet<string> seenChanges,
            char state,
            string path)
        {
            if (result == null || string.IsNullOrWhiteSpace(path))
                return;

            // The same path can be notified once per merged range.
            // Count/list each exact state+path once.
            string key = state + ":" + path;

            if (seenChanges != null && !seenChanges.Add(key))
                return;

            switch (state)
            {
                case 'A':
                    result.Added++;
                    break;

                case 'D':
                    result.Deleted++;
                    break;

                case 'U':
                case 'G':
                case 'M':
                case 'R':
                    result.Updated++;
                    break;

                default:
                    return;
            }

            result.RealChanges++;
            result.Files.Add(new MergeFileInfo
            {
                State = state,
                Path = path
            });
        }

        private static void AddConflict(
            MergeFileResult result,
            HashSet<string> seenConflicts,
            string path,
            bool isTreeConflict = false)
        {
            if (result == null)
                return;

            if (isTreeConflict)
                result.HasTreeConflicts = true;

            if (string.IsNullOrWhiteSpace(path))
            {
                result.Conflicts++;
                return;
            }

            // One file entry per conflicted path. Text+property conflicts
            // on the same path are still raised by the summary floor.
            if (seenConflicts != null && !seenConflicts.Add(path))
                return;

            result.Conflicts++;
            result.Files.Add(new MergeFileInfo
            {
                State = 'C',
                Path = path
            });
        }

        private static bool IsMergeInfoOnlyPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return true;

            string normalized = path.Trim().TrimEnd('/', '\\');

            return string.Equals(
                normalized,
                ".",
                StringComparison.Ordinal);
        }

        private static string StripFromSuffix(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            const string marker = " (from ";
            int index = path.LastIndexOf(marker, StringComparison.Ordinal);

            if (index < 0 || !path.EndsWith(")", StringComparison.Ordinal))
                return path;

            int innerStart = index + marker.Length;
            int innerLength = path.Length - innerStart - 1;

            if (innerLength <= 0)
                return path;

            string inner = path.Substring(innerStart, innerLength);

            if (inner.IndexOf(':') < 0 && inner.IndexOf('@') < 0)
                return path;

            return path.Substring(0, index).TrimEnd();
        }

        private static bool TryExtractSkippedPath(
            string textLine,
            out string path)
        {
            path = string.Empty;

            if (string.IsNullOrWhiteSpace(textLine) ||
                !textLine.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string rest = textLine.Substring("Skipped".Length).TrimStart();

            // Summary line is handled before this method; never treat
            // "paths:" as a skipped path.
            if (rest.StartsWith("paths", StringComparison.OrdinalIgnoreCase))
                return false;

            const string missingTarget = "missing target:";

            if (rest.StartsWith(missingTarget, StringComparison.OrdinalIgnoreCase))
            {
                string remainder = rest.Substring(missingTarget.Length).Trim();
                path = UnquoteWhole(remainder);
                return !string.IsNullOrWhiteSpace(path);
            }

            // "Skipped updating working copy at '...'" is not a skipped
            // merge target.
            if (rest.StartsWith("updating", StringComparison.OrdinalIgnoreCase))
                return false;

            if (rest.Length > 0 && (rest[0] == '\'' || rest[0] == '"'))
            {
                path = ExtractQuotedPrefix(rest);
                return !string.IsNullOrWhiteSpace(path);
            }

            // Unquoted form: keep the whole remainder so paths with spaces
            // are not truncated to the first word. Strip a trailing reason.
            string candidate = rest;

            int reasonIndex = candidate.IndexOf(" -- ", StringComparison.Ordinal);

            if (reasonIndex >= 0)
                candidate = candidate.Substring(0, reasonIndex);

            path = UnquoteWhole(candidate.Trim());
            return !string.IsNullOrWhiteSpace(path);
        }

        private static string ExtractQuotedPrefix(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2)
                return string.Empty;

            char quote = value[0];

            // Prefer the closing quote that is followed by end-of-line or
            // by a " -- reason" suffix; paths may contain apostrophes.
            for (int i = value.Length - 1; i > 0; i--)
            {
                if (value[i] != quote)
                    continue;

                string tail = value.Substring(i + 1).Trim();

                if (tail.Length == 0 ||
                    tail.StartsWith("--", StringComparison.Ordinal))
                {
                    return value.Substring(1, i - 1).Trim();
                }
            }

            int firstClose = value.IndexOf(quote, 1);

            return firstClose > 1
                ? value.Substring(1, firstClose - 1).Trim()
                : string.Empty;
        }

        private static string UnquoteWhole(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string trimmed = value.Trim();

            if (trimmed.Length >= 2 &&
                ((trimmed[0] == '\'' && trimmed[trimmed.Length - 1] == '\'') ||
                 (trimmed[0] == '"' && trimmed[trimmed.Length - 1] == '"')))
            {
                return trimmed.Substring(1, trimmed.Length - 2).Trim();
            }

            return trimmed;
        }

        private static string ExtractPathFromConflictLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return string.Empty;

            int start = line.IndexOf('\'');

            if (start >= 0)
            {
                string quoted = ExtractQuotedPrefix(line.Substring(start));

                if (!string.IsNullOrWhiteSpace(quoted))
                    return quoted;
            }

            start = line.IndexOf('"');

            if (start >= 0)
            {
                string quoted = ExtractQuotedPrefix(line.Substring(start));

                if (!string.IsNullOrWhiteSpace(quoted))
                    return quoted;
            }

            return string.Empty;
        }
    }
}
