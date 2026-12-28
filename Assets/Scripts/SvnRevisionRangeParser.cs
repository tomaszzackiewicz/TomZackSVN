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
        // Limit liczby rewizji w pojedynczym zakresie (literówka '1:999999999' nie
        // powinna mielić miliardów wpisów). Nadmiar jest odrzucany z ostrzeżeniem.
        private const long MaxRangeSpan = 100_000;

        private static readonly char[] Separators = { ',', ' ', ';', '\t', '\r', '\n' };

        public static List<SvnRevisionItem> Parse(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return new List<SvnRevisionItem>();

            string[] rawTokens = input.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            if (rawTokens.Length == 0)
                return new List<SvnRevisionItem>();

            var revisions = new SortedSet<long>();

            for (int i = 0; i < rawTokens.Length; i++)
            {
                string token = TrimRevisionPrefix(rawTokens[i]);
                if (token.Length == 0)
                    continue;

                int colonIndex = token.IndexOf(':');
                if (colonIndex >= 0)
                {
                    if (token.IndexOf(':', colonIndex + 1) >= 0)
                        continue;

                    string left = TrimRevisionPrefix(token.Substring(0, colonIndex));
                    string right = TrimRevisionPrefix(token.Substring(colonIndex + 1));

                    if (!TryParseRevision(left, out long start) || !TryParseRevision(right, out long end))
                        continue;

                    if (start > end)
                        (start, end) = (end, start);

                    if (end < 1)
                        continue;

                    if (start < 1)
                        start = 1;

                    long span = end - start;
                    if (span < 0 || span >= MaxRangeSpan)
                    {
                        LogWarningSafe(
                            $"[RevisionParser] Range r{start}:r{end} exceeds limit ({MaxRangeSpan}) — token ignored.");
                        continue;
                    }

                    for (long rev = start; rev <= end; rev++)
                        revisions.Add(rev);
                }
                else if (TryParseRevision(token, out long rev) && rev >= 1)
                {
                    revisions.Add(rev);
                }
            }

            if (revisions.Count == 0)
                return new List<SvnRevisionItem>();

            // Scal ciągłe bieguny w pojedyncze zakresy:
            // "140:150" -> (140, 150); "150,148:150" -> (148, 150); "10,20" -> (10,10), (20,20).
            var result = new List<SvnRevisionItem>();
            long? runStart = null;
            long prev = 0;

            foreach (long rev in revisions)
            {
                if (runStart == null)
                {
                    runStart = rev;
                }
                else if (rev != prev + 1)
                {
                    result.Add(new SvnRevisionItem(runStart.Value, prev));
                    runStart = rev;
                }

                prev = rev;
            }

            if (runStart != null)
                result.Add(new SvnRevisionItem(runStart.Value, prev));

            return result;
        }

        private static string TrimRevisionPrefix(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            string trimmed = value.Trim();
            int start = 0;
            while (start < trimmed.Length && (trimmed[start] == 'r' || trimmed[start] == 'R'))
                start++;

            return start == 0 ? trimmed : trimmed.Substring(start).Trim();
        }

        private static bool TryParseRevision(string value, out long revision)
        {
            return long.TryParse(
                value,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out revision);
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
