using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using static SVN.Core.SVNMerge;

namespace SVN.Core
{
    public static class SvnMergeOutputParser
    {
        private static readonly HashSet<char> ValidMergeStates =
            new HashSet<char>("UADGRCM".ToCharArray());

        // Standardowy format statusu SVN:
        // "U   path" — status w pierwszej kolumnie
        // "   U path" — status w drugiej kolumnie
        // Pierwsze dwa znaki to kolumny statusu, po nich musi być separator.
        private static readonly Regex MergeLineRegex =
            new Regex(
                @"^([ ADFGMCUR])([ ADFGMCUR])\s+(\S.*)$",
                RegexOptions.CultureInvariant);

        private static readonly Regex SkippedQuotedRegex =
            new Regex(
                @"^Skipped\s+(?:missing target:\s*)?['""]([^'""]+)['""]",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex SkippedUnquotedRegex =
            new Regex(
                @"^Skipped\s+(?:missing target:\s*)?(\S+)",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex ConflictSummaryRegex =
            new Regex(
                @"^(Text|Tree|Property)\s+conflicts\s*:",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        public static MergeFileResult Parse(string output)
        {
            var result = new MergeFileResult();

            if (string.IsNullOrWhiteSpace(output))
                return result;

            string[] lines = output.Split(
                new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string rawLine in lines)
            {
                if (string.IsNullOrWhiteSpace(rawLine))
                    continue;

                // Do sprawdzania komunikatów używamy przyciętej kopii.
                // Parsowanie kolumn statusu wykonujemy na rawLine.
                string textLine = rawLine.Trim();

                if (ContainsIgnoreCase(textLine, "already up to date"))
                    continue;

                if (ContainsIgnoreCase(textLine, "Recording mergeinfo") ||
                    ContainsIgnoreCase(textLine, "recorded mergeinfo"))
                {
                    result.MergeInfoUpdated = true;
                    continue;
                }

                // To są podsumowania, a nie osobne konflikty.
                if (ConflictSummaryRegex.IsMatch(textLine) ||
                    ContainsIgnoreCase(textLine, "Summary of conflicts"))
                {
                    continue;
                }

                if (TryExtractSkippedPath(textLine, out string skippedPath))
                {
                    result.Skipped++;

                    if (!string.IsNullOrWhiteSpace(skippedPath))
                        result.SkippedPaths.Add(skippedPath);

                    continue;
                }

                Match statusMatch = MergeLineRegex.Match(rawLine);

                // Najpierw parsujemy status wiersza. Dzięki temu ścieżka,
                // która zawiera słowa "tree conflict", nie zostanie uznana
                // za opis konfliktu.
                if (statusMatch.Success)
                {
                    char col1 = statusMatch.Groups[1].Value[0];
                    char col2 = statusMatch.Groups[2].Value[0];
                    string path = StripFromSuffix(
                        statusMatch.Groups[3].Value.Trim());

                    if (col1 == 'C' || col2 == 'C')
                    {
                        AddConflict(result, path);
                        continue;
                    }

                    if (col1 == ' ' && col2 == ' ')
                        continue;

                    if (IsMergeInfoOnlyPath(path))
                    {
                        result.MergeInfoUpdated = true;
                        continue;
                    }

                    // Druga kolumna opisuje property/status roboczej kopii.
                    if (col1 == ' ')
                    {
                        switch (col2)
                        {
                            case 'A':
                                AddChange(result, 'A', path);
                                break;

                            case 'D':
                                AddChange(result, 'D', path);
                                break;

                            case 'U':
                            case 'G':
                            case 'M':
                            case 'R':
                                AddChange(result, col2, path);
                                break;

                            // E oznacza zwykle istniejący element;
                            // samo w sobie nie jest zmianą do zliczenia.
                            case 'E':
                            case ' ':
                                break;
                        }

                        continue;
                    }

                    // E w pierwszej kolumnie nie jest zwykłym stanem
                    // zmiany merge. Nie klasyfikujemy go arbitralnie jako U.
                    if (col1 == 'E')
                        continue;

                    if (!ValidMergeStates.Contains(col1))
                        continue;

                    AddChange(result, col1, path);
                    continue;
                }

                // Opis konfliktu drzewa może wystąpić jako osobna linia,
                // bez kolumn statusu. Podsumowania zostały odfiltrowane wyżej.
                if (ContainsIgnoreCase(textLine, "tree conflict"))
                {
                    string conflictPath =
                        ExtractPathFromConflictLine(textLine);

                    if (!string.IsNullOrWhiteSpace(conflictPath))
                        AddConflict(result, StripFromSuffix(conflictPath));
                    else
                        result.HasTreeConflicts = true;
                }
            }

            return result;
        }

        private static void AddChange(
            MergeFileResult result,
            char state,
            string path)
        {
            if (result == null || string.IsNullOrWhiteSpace(path))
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

        private static void AddConflict(MergeFileResult result, string path)
        {
            if (result == null)
                return;

            result.Conflicts++;
            result.HasTreeConflicts = true;

            if (!string.IsNullOrWhiteSpace(path))
            {
                result.Files.Add(new MergeFileInfo
                {
                    State = 'C',
                    Path = path
                });
            }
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

        private static bool ContainsIgnoreCase(string value, string search)
        {
            return value != null &&
                   value.IndexOf(
                       search,
                       StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string StripFromSuffix(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            // Usuwamy wyłącznie typowy, końcowy opis źródła merge:
            // "file.txt (from /branch/file.txt:123)"
            // Nie obcinamy tekstu, jeśli nie wygląda na kompletny sufiks.
            int index = path.LastIndexOf(" (from ", StringComparison.Ordinal);

            if (index < 0 || !path.EndsWith(")", StringComparison.Ordinal))
                return path;

            return path.Substring(0, index).TrimEnd();
        }

        private static bool TryExtractSkippedPath(
            string textLine,
            out string path)
        {
            path = string.Empty;

            Match quoted = SkippedQuotedRegex.Match(textLine);

            if (quoted.Success)
            {
                path = quoted.Groups[1].Value.Trim();
                return !string.IsNullOrWhiteSpace(path);
            }

            Match unquoted = SkippedUnquotedRegex.Match(textLine);

            if (unquoted.Success)
            {
                path = unquoted.Groups[1].Value.Trim().Trim('\'', '"');
                return !string.IsNullOrWhiteSpace(path);
            }

            return false;
        }

        private static string ExtractPathFromConflictLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return string.Empty;

            int start = line.IndexOf('\'');

            if (start >= 0)
            {
                int end = line.IndexOf('\'', start + 1);

                if (end > start + 1)
                    return line.Substring(start + 1, end - start - 1).Trim();
            }

            start = line.IndexOf('"');

            if (start >= 0)
            {
                int end = line.IndexOf('"', start + 1);

                if (end > start + 1)
                    return line.Substring(start + 1, end - start - 1).Trim();
            }

            return string.Empty;
        }
    }
}