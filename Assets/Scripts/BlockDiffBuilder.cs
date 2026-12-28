using System;
using System.Collections.Generic;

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

        private readonly struct EditEntry
        {
            public readonly DiffOp Op;
            public readonly int OldIdx;
            public readonly int NewIdx;
            public readonly string Text;

            public EditEntry(DiffOp op, int oldIdx, int newIdx, string text)
            {
                Op = op;
                OldIdx = oldIdx;
                NewIdx = newIdx;
                Text = text;
            }
        }

        private const long MaxLcsCells = 12_000_000L;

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
            if (n == 0 && m == 0)
                return result;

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

            var edits = new List<EditEntry>(aMidLen + bMidLen + 16);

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
                    edits.Add(new EditEntry(DiffOp.Remove, idx, -1, a[idx]));
                    result.Removed++;
                }
            }
            else if (bMidLen > 0)
            {
                for (int j = 0; j < bMidLen; j++)
                {
                    int idx = prefix + j;
                    edits.Add(new EditEntry(DiffOp.Add, -1, idx, b[idx]));
                    result.Added++;
                }
            }

            result.Unchanged = prefix + suffix;

            if (edits.Count == 0)
                return result;

            BuildHunks(a, b, prefix, edits, contextLines, result);
            return result;
        }

        private static void AppendLcsEdits(
            string[] a, int aStart, int aLen,
            string[] b, int bStart, int bLen,
            List<EditEntry> edits,
            DiffResult result)
        {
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
                    edits.Add(new EditEntry(DiffOp.Remove, oldIdx, -1, a[oldIdx]));
                    result.Removed++;
                    x++;
                }
                else
                {
                    int newIdx = bStart + y;
                    edits.Add(new EditEntry(DiffOp.Add, -1, newIdx, b[newIdx]));
                    result.Added++;
                    y++;
                }
            }

            while (x < aLen)
            {
                int oldIdx = aStart + x;
                edits.Add(new EditEntry(DiffOp.Remove, oldIdx, -1, a[oldIdx]));
                result.Removed++;
                x++;
            }

            while (y < bLen)
            {
                int newIdx = bStart + y;
                edits.Add(new EditEntry(DiffOp.Add, -1, newIdx, b[newIdx]));
                result.Added++;
                y++;
            }
        }

        private static void AppendFastMidEdits(
            string[] a, int aStart, int aLen,
            string[] b, int bStart, int bLen,
            List<EditEntry> edits,
            DiffResult result)
        {
            for (int i = 0; i < aLen; i++)
            {
                int oldIdx = aStart + i;
                edits.Add(new EditEntry(DiffOp.Remove, oldIdx, -1, a[oldIdx]));
                result.Removed++;
            }

            for (int j = 0; j < bLen; j++)
            {
                int newIdx = bStart + j;
                edits.Add(new EditEntry(DiffOp.Add, -1, newIdx, b[newIdx]));
                result.Added++;
            }
        }

        private static void BuildHunks(
            string[] a,
            string[] b,
            int prefix,
            List<EditEntry> edits,
            int contextLines,
            DiffResult result)
        {
            int mergeGapThreshold = contextLines * 2;
            var ranges = new List<(int oStart, int oEnd, int nStart, int nEnd, int editStart, int editEnd)>();

            int i = 0;
            while (i < edits.Count)
            {
                int start = i;
                int minO = int.MaxValue, maxO = int.MinValue;
                int minN = int.MaxValue, maxN = int.MinValue;
                int anchorO = prefix;
                int anchorN = prefix;

                void Include(int eIdx)
                {
                    var e = edits[eIdx];
                    if (e.OldIdx >= 0)
                    {
                        if (e.OldIdx < minO) minO = e.OldIdx;
                        if (e.OldIdx > maxO) maxO = e.OldIdx;
                        anchorO = e.OldIdx + 1;
                    }
                    if (e.NewIdx >= 0)
                    {
                        if (e.NewIdx < minN) minN = e.NewIdx;
                        if (e.NewIdx > maxN) maxN = e.NewIdx;
                        anchorN = e.NewIdx + 1;
                    }
                }

                Include(start);
                int end = start;
                while (end + 1 < edits.Count)
                {
                    var next = edits[end + 1];
                    int nextO = next.OldIdx >= 0 ? next.OldIdx : anchorO;
                    int nextN = next.NewIdx >= 0 ? next.NewIdx : anchorN;
                    int curO = maxO != int.MinValue ? maxO + 1 : anchorO;
                    int curN = maxN != int.MinValue ? maxN + 1 : anchorN;

                    int gapO = Math.Max(0, nextO - curO);
                    int gapN = Math.Max(0, nextN - curN);
                    int gap = Math.Max(gapO, gapN);

                    if (gap <= mergeGapThreshold)
                    {
                        end++;
                        Include(end);
                    }
                    else
                    {
                        break;
                    }
                }

                int oStart = minO == int.MaxValue ? Math.Max(0, Math.Min(a.Length, anchorO - contextLines)) : Math.Max(0, minO - contextLines);
                int oEnd = maxO == int.MinValue ? -1 : Math.Min(a.Length - 1, maxO + contextLines);
                int nStart = minN == int.MaxValue ? Math.Max(0, Math.Min(b.Length, anchorN - contextLines)) : Math.Max(0, minN - contextLines);
                int nEnd = maxN == int.MinValue ? -1 : Math.Min(b.Length - 1, maxN + contextLines);

                ranges.Add((oStart, oEnd, nStart, nEnd, start, end));
                i = end + 1;
            }

            foreach (var r in ranges)
            {
                var hunk = new DiffHunk
                {
                    OldStart = r.oEnd >= r.oStart ? r.oStart + 1 : Math.Min(a.Length, r.oStart) + 1,
                    NewStart = r.nEnd >= r.nStart ? r.nStart + 1 : Math.Min(b.Length, r.nStart) + 1
                };

                int oCur = r.oStart;
                int nCur = r.nStart;
                int eCur = r.editStart;

                while (eCur <= r.editEnd)
                {
                    var e = edits[eCur];
                    int targetO = e.OldIdx >= 0 ? e.OldIdx : oCur;
                    int targetN = e.NewIdx >= 0 ? e.NewIdx : nCur;

                    while (oCur < targetO && nCur < targetN && oCur < a.Length && nCur < b.Length)
                    {
                        hunk.Lines.Add(new DiffLine(DiffOp.Context, oCur + 1, nCur + 1, a[oCur]));
                        hunk.OldCount++;
                        hunk.NewCount++;
                        oCur++;
                        nCur++;
                    }

                    while (eCur <= r.editEnd && edits[eCur].Op == DiffOp.Remove)
                    {
                        var rem = edits[eCur];
                        hunk.Lines.Add(new DiffLine(DiffOp.Remove, rem.OldIdx + 1, 0, rem.Text));
                        hunk.OldCount++;
                        if (rem.OldIdx >= 0) oCur = rem.OldIdx + 1;
                        eCur++;
                    }

                    while (eCur <= r.editEnd && edits[eCur].Op == DiffOp.Add)
                    {
                        var add = edits[eCur];
                        hunk.Lines.Add(new DiffLine(DiffOp.Add, 0, add.NewIdx + 1, add.Text));
                        hunk.NewCount++;
                        if (add.NewIdx >= 0) nCur = add.NewIdx + 1;
                        eCur++;
                    }
                }

                while (oCur <= r.oEnd && nCur < b.Length && oCur < a.Length &&
                       string.Equals(a[oCur], b[nCur], StringComparison.Ordinal))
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
