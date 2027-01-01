using System;
using System.Collections.Generic;
using System.Globalization;

namespace SVN.Core
{
    public readonly struct SvnRevisionItem
    {
        public readonly long Start;
        public readonly long End;

        public bool IsRange => Start != End;

        public SvnRevisionItem(long start, long end)
        {
            Start = start;
            End = end;
        }
    }

    public static class SvnRevisionRangeParser
    {
        // Limit łącznej liczby rewizji po scaleniu zakresów. Literówka
        // w stylu '1:999999999' ma zostać odrzucona, a nie mielona.
        private const long MaxTotalRevisions = 100_000;

        private static readonly char[] Separators = { ',', ' ', ';', '\t', '\r', '\n' };

        // Zwraca false, gdy input jest pusty, zawiera błędny token albo
        // przekracza limit. Błędne tokeny trafiają do invalidTokens,
        // nic nie jest po cichu ignorowane ani zamieniane miejscami.
        public static bool TryParse(
            string input,
            out List<SvnRevisionItem> items,
            out List<string> invalidTokens)
        {
            items = new List<SvnRevisionItem>();
            invalidTokens = new List<string>();

            if (string.IsNullOrWhiteSpace(input))
                return false;

            string[] rawTokens = input.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (rawTokens.Length == 0)
                return false;

            var intervals = new List<SvnRevisionItem>();

            for (int i = 0; i < rawTokens.Length; i++)
            {
                string token = rawTokens[i].Trim();
                if (token.Length == 0)
                    continue;

                int colonIndex = token.IndexOf(':');
                if (colonIndex >= 0)
                {
                    if (token.IndexOf(':', colonIndex + 1) >= 0 ||
                        !TryParseRevision(token.Substring(0, colonIndex), out long start) ||
                        !TryParseRevision(token.Substring(colonIndex + 1), out long end) ||
                        start > end)
                    {
                        invalidTokens.Add(token);
                        continue;
                    }

                    intervals.Add(new SvnRevisionItem(start, end));
                }
                else if (TryParseRevision(token, out long rev))
                {
                    intervals.Add(new SvnRevisionItem(rev, rev));
                }
                else
                {
                    invalidTokens.Add(token);
                }
            }

            if (invalidTokens.Count > 0 || intervals.Count == 0)
                return false;

            // Scalanie przedziałów bez rozwijania ich do pojedynczych
            // rewizji: "140:150" -> (140,150), "150,148:150" -> (148,150),
            // "10,20" -> (10,10), (20,20), "10:12,13" -> (10,13).
            intervals.Sort((a, b) =>
                a.Start != b.Start
                    ? a.Start.CompareTo(b.Start)
                    : a.End.CompareTo(b.End));

            long totalRevisions = 0;
            long runStart = intervals[0].Start;
            long runEnd = intervals[0].End;

            for (int i = 1; i < intervals.Count; i++)
            {
                var next = intervals[i];

                bool overlapsOrAdjacent =
                    runEnd == long.MaxValue || next.Start <= runEnd + 1;

                if (overlapsOrAdjacent)
                {
                    if (next.End > runEnd)
                        runEnd = next.End;
                }
                else
                {
                    if (!TryAddInterval(items, runStart, runEnd, ref totalRevisions))
                    {
                        invalidTokens.Add($"total over {MaxTotalRevisions} revisions");
                        items.Clear();
                        return false;
                    }

                    runStart = next.Start;
                    runEnd = next.End;
                }
            }

            if (!TryAddInterval(items, runStart, runEnd, ref totalRevisions))
            {
                invalidTokens.Add($"total over {MaxTotalRevisions} revisions");
                items.Clear();
                return false;
            }

            return items.Count > 0;
        }

        // Zgodność wsteczna dla starych wywołań. Nowy kod powinien używać
        // TryParse, żeby pokazać użytkownikowi błędne tokeny.
        public static List<SvnRevisionItem> Parse(string input)
        {
            if (TryParse(input, out var items, out var invalidTokens))
                return items;

            if (invalidTokens.Count > 0)
            {
                LogWarningSafe(
                    $"[RevisionParser] Invalid token(s) ignored by legacy Parse: {string.Join(", ", invalidTokens)}");
            }

            return new List<SvnRevisionItem>();
        }

        private static bool TryAddInterval(
            List<SvnRevisionItem> items,
            long start,
            long end,
            ref long totalRevisions)
        {
            long count = end - start + 1;
            if (count <= 0 || totalRevisions > MaxTotalRevisions - count)
                return false;

            totalRevisions += count;
            items.Add(new SvnRevisionItem(start, end));
            return true;
        }

        // Akceptuje "150" i "r150". Odrzuca "rr150", "r", "0", "-5",
        // "HEAD" i wszystko, co nie jest dodatnią liczbą.
        private static bool TryParseRevision(string value, out long revision)
        {
            revision = 0;
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string trimmed = value.Trim();

            if (trimmed.Length > 1 &&
                (trimmed[0] == 'r' || trimmed[0] == 'R') &&
                char.IsDigit(trimmed[1]))
            {
                trimmed = trimmed.Substring(1);
            }

            for (int i = 0; i < trimmed.Length; i++)
            {
                if (!char.IsDigit(trimmed[i]))
                    return false;
            }

            return long.TryParse(
                       trimmed,
                       NumberStyles.None,
                       CultureInfo.InvariantCulture,
                       out revision)
                   && revision > 0;
        }

        private static void LogWarningSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown)
                return;

            try { SVNLogBridge.LogWarning(message); }
            catch { }
        }
    }
}