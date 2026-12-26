using System;
using System.Collections.Generic;
using System.Text;

namespace SVN.Core
{
    public static class BlockDiffBuilder
    {
        public enum DiffOp : byte
        {
            Context,
            Remove,
            Add
        }

        public readonly struct DiffLine
        {
            public readonly DiffOp Op;
            public readonly int OldLine; // 1-based, 0 jeśli brak
            public readonly int NewLine; // 1-based, 0 jeśli brak
            public readonly string Text;

            public DiffLine(DiffOp op, int oldLine, int newLine, string text)
            {
                Op = op;
                OldLine = oldLine;
                NewLine = newLine;
                Text = text;
            }
        }

        public sealed class DiffHunk
        {
            public int OldStart;
            public int OldCount;
            public int NewStart;
            public int NewCount;
            public readonly List<DiffLine> Lines = new List<DiffLine>();
        }

        public sealed class DiffResult
        {
            public int Added;
            public int Removed;
            public int Unchanged;
            public bool UsedFastFallback;
            public readonly List<DiffHunk> Hunks = new List<DiffHunk>();
        }

        // Bezpiecznik na tablicę DP LCS (np. 16M komórek ~ 64 MB przy int, tu używamy int[n+1, m+1] dla małych/średnich bloków)
        private const int MaxLcsCells = 12_000_000;

        public static DiffResult Build(
            string[] oldLines,
            string[] newLines,
            int contextLines = 3,
            bool normalizeLineEndings = true)
        {
            oldLines ??= Array.Empty<string>();
            newLines ??= Array.Empty<string>();
            contextLines = Math.Max(0, contextLines);

            string[] a = normalizeLineEndings ? NormalizeLines(oldLines) : oldLines;
            string[] b = normalizeLineEndings ? NormalizeLines(newLines) : newLines;

            var result = new DiffResult();

            int n = a.Length;
            int m = b.Length;

            // 1. Wspólny prefiks
            int prefix = 0;
            int minLen = Math.Min(n, m);
            while (prefix < minLen && string.Equals(a[prefix], b[prefix], StringComparison.Ordinal))
                prefix++;

            // 2. Wspólny sufiks
            int suffix = 0;
            while (suffix < (minLen - prefix) &&
                   string.Equals(a[n - 1 - suffix], b[m - 1 - suffix], StringComparison.Ordinal))
                suffix++;

            int aMidLen = n - prefix - suffix;
            int bMidLen = m - prefix - suffix;

            var edits = new List<(DiffOp op, int oldIdx, int newIdx, string text)>(aMidLen + bMidLen + 16);

            if (aMidLen > 0 && bMidLen > 0)
            {
                long cells = (long)aMidLen * bMidLen;
                if (cells <= MaxLcsCells)
                {
                    AppendLcsEdits(a, prefix, aMidLen, b, prefix, bMidLen, edits, result);
                }
                else
                {
                    result.UsedFastFallback = true;
                    AppendFastMidEdits(a, prefix, aMidLen, b, prefix, bMidLen, edits, result);
                }
            }
            else if (aMidLen > 0)
            {
                for (int i = 0; i < aMidLen; i++)
                {
                    int idx = prefix + i;
                    edits.Add((DiffOp.Remove, idx, -1, a[idx]));
                    result.Removed++;
                }
            }
            else if (bMidLen > 0)
            {
                for (int j = 0; j < bMidLen; j++)
                {
                    int idx = prefix + j;
                    edits.Add((DiffOp.Add, -1, idx, b[idx]));
                    result.Added++;
                }
            }

            result.Unchanged = prefix + suffix;

            if (edits.Count == 0)
                return result;

            // 3. Grupowanie zmian w hunki z kontekstem i scalanie sąsiednich hunków
            BuildHunks(a, b, prefix, edits, contextLines, result);
            return result;
        }

        private static void AppendLcsEdits(
            string[] a, int aStart, int aLen,
            string[] b, int bStart, int bLen,
            List<(DiffOp op, int oldIdx, int newIdx, string text)> edits,
            DiffResult result)
        {
            // Hashowanie linii przyspiesza porównania w pętli DP; weryfikacja StringComparison.Ordinal chroni przed kolizją.
            ulong[] hashA = new ulong[aLen];
            ulong[] hashB = new ulong[bLen];
            for (int i = 0; i < aLen; i++) hashA[i] = Fnv1a64(a[aStart + i]);
            for (int j = 0; j < bLen; j++) hashB[j] = Fnv1a64(b[bStart + j]);

            int[,] dp = new int[aLen + 1, bLen + 1];

            for (int i = aLen - 1; i >= 0; i--)
            {
                for (int j = bLen - 1; j >= 0; j--)
                {
                    if (hashA[i] == hashB[j] &&
                        string.Equals(a[aStart + i], b[bStart + j], StringComparison.Ordinal))
                    {
                        dp[i, j] = dp[i + 1, j + 1] + 1;
                    }
                    else
                    {
                        int down = dp[i + 1, j];
                        int right = dp[i, j + 1];
                        dp[i, j] = down >= right ? down : right;
                    }
                }
            }

            int x = 0, y = 0;
            while (x < aLen && y < bLen)
            {
                if (hashA[x] == hashB[y] &&
                    string.Equals(a[aStart + x], b[bStart + y], StringComparison.Ordinal))
                {
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    int oldIdx = aStart + x;
                    edits.Add((DiffOp.Remove, oldIdx, -1, a[oldIdx]));
                    result.Removed++;
                    x++;
                }
                else
                {
                    int newIdx = bStart + y;
                    edits.Add((DiffOp.Add, -1, newIdx, b[newIdx]));
                    result.Added++;
                    y++;
                }
            }

            while (x < aLen)
            {
                int oldIdx = aStart + x;
                edits.Add((DiffOp.Remove, oldIdx, -1, a[oldIdx]));
                result.Removed++;
                x++;
            }

            while (y < bLen)
            {
                int newIdx = bStart + y;
                edits.Add((DiffOp.Add, -1, newIdx, b[newIdx]));
                result.Added++;
                y++;
            }
        }

        private static void AppendFastMidEdits(
            string[] a, int aStart, int aLen,
            string[] b, int bStart, int bLen,
            List<(DiffOp op, int oldIdx, int newIdx, string text)> edits,
            DiffResult result)
        {
            for (int i = 0; i < aLen; i++)
            {
                int oldIdx = aStart + i;
                edits.Add((DiffOp.Remove, oldIdx, -1, a[oldIdx]));
                result.Removed++;
            }

            for (int j = 0; j < bLen; j++)
            {
                int newIdx = bStart + j;
                edits.Add((DiffOp.Add, -1, newIdx, b[newIdx]));
                result.Added++;
            }
        }

        private static void BuildHunks(
            string[] a,
            string[] b,
            int prefix,
            List<(DiffOp op, int oldIdx, int newIdx, string text)> edits,
            int contextLines,
            DiffResult result)
        {
            // Wyznacz zakresy [oldStart..oldEnd] i [newStart..newEnd] dla każdego wpisu edycji
            // i scalaj te, które są oddalone o <= 2 * contextLines.
            var ranges = new List<(int oStart, int oEnd, int nStart, int nEnd, int editStart, int editEnd)>();

            int i = 0;
            while (i < edits.Count)
            {
                int start = i;
                int minO = int.MaxValue, maxO = int.MinValue;
                int minN = int.MaxValue, maxN = int.MinValue;

                void Include(int eIdx)
                {
                    var e = edits[eIdx];
                    if (e.oldIdx >= 0)
                    {
                        if (e.oldIdx < minO) minO = e.oldIdx;
                        if (e.oldIdx > maxO) maxO = e.oldIdx;
                    }
                    if (e.newIdx >= 0)
                    {
                        if (e.newIdx < minN) minN = e.newIdx;
                        if (e.newIdx > maxN) maxN = e.newIdx;
                    }
                }

                Include(start);
                int end = start;
                while (end + 1 < edits.Count)
                {
                    var next = edits[end + 1];
                    int gapO = (next.oldIdx >= 0 && maxO != int.MinValue) ? (next.oldIdx - maxO - 1) : 0;
                    int gapN = (next.newIdx >= 0 && maxN != int.MinValue) ? (next.newIdx - maxN - 1) : 0;
                    int gap = Math.Max(gapO, gapN);

                    if (gap <= contextLines * 2)
                    {
                        end++;
                        Include(end);
                    }
                    else
                    {
                        break;
                    }
                }

                int oStart = (minO == int.MaxValue) ? prefix : Math.Max(0, minO - contextLines);
                int oEnd = (maxO == int.MinValue) ? prefix - 1 : Math.Min(a.Length - 1, maxO + contextLines);
                int nStart = (minN == int.MaxValue) ? prefix : Math.Max(0, minN - contextLines);
                int nEnd = (maxN == int.MinValue) ? prefix - 1 : Math.Min(b.Length - 1, maxN + contextLines);

                ranges.Add((oStart, oEnd, nStart, nEnd, start, end));
                i = end + 1;
            }

            foreach (var r in ranges)
            {
                var hunk = new DiffHunk
                {
                    OldStart = r.oStart + 1,
                    NewStart = r.nStart + 1
                };

                int oCur = r.oStart;
                int nCur = r.nStart;
                int eCur = r.editStart;

                while (eCur <= r.editEnd)
                {
                    var e = edits[eCur];

                    // Kontekst przed zmianą
                    while (oCur < e.oldIdx && nCur < e.newIdx && oCur <= r.oEnd && nCur <= r.nEnd)
                    {
                        hunk.Lines.Add(new DiffLine(DiffOp.Context, oCur + 1, nCur + 1, a[oCur]));
                        hunk.OldCount++;
                        hunk.NewCount++;
                        oCur++;
                        nCur++;
                    }

                    // Ciąg usunięć i dodań w tym samym miejscu
                    while (eCur <= r.editEnd && edits[eCur].op == DiffOp.Remove)
                    {
                        var rem = edits[eCur];
                        hunk.Lines.Add(new DiffLine(DiffOp.Remove, rem.oldIdx + 1, 0, rem.text));
                        hunk.OldCount++;
                        oCur = rem.oldIdx + 1;
                        eCur++;
                    }

                    while (eCur <= r.editEnd && edits[eCur].op == DiffOp.Add)
                    {
                        var add = edits[eCur];
                        hunk.Lines.Add(new DiffLine(DiffOp.Add, 0, add.newIdx + 1, add.text));
                        hunk.NewCount++;
                        nCur = add.newIdx + 1;
                        eCur++;
                    }
                }

                // Kontekst po ostatniej zmianie w hunku
                while (oCur <= r.oEnd && nCur <= r.nEnd)
                {
                    hunk.Lines.Add(new DiffLine(DiffOp.Context, oCur + 1, nCur + 1, a[oCur]));
                    hunk.OldCount++;
                    hunk.NewCount++;
                    oCur++;
                    nCur++;
                }

                result.Hunks.Add(hunk);
            }
        }

        private static string[] NormalizeLines(string[] lines)
        {
            var res = new string[lines.Length];
            for (int i = 0; i < lines.Length; i++)
                res[i] = (lines[i] ?? string.Empty).TrimEnd('\r');
            return res;
        }

        private static ulong Fnv1a64(string s)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            if (s == null) return hash;

            for (int i = 0; i < s.Length; i++)
            {
                hash ^= s[i];
                hash *= prime;
            }
            return hash;
        }
    }
}
