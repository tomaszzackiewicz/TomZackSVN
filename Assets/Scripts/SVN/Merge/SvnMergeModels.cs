using System;
using System.Collections.Generic;

namespace SVN.Core
{
    internal static class SvnMergeLimits
    {
        // Exact-revision Undo stores the whole list in the snapshot and
        // passes it back as -c -r1,-r2,...; keep the command bounded.
        internal const int MaxUndoListRevisions = 1000;
    }

    internal sealed class SvnMergeContext
    {
        internal SvnPathSettings Paths;
        internal string OpDir = string.Empty;        // anchor: WorkingDir + WcAnchorLocalPath
        internal string RepoRoot = string.Empty;
        internal string TrunkUrl = string.Empty;
        internal string CurrentUrl = string.Empty;
        internal string SourceRepoPath = string.Empty;
        internal string SourceUrl = string.Empty;
        internal SvnWcInfo Wc;
    }

    internal sealed class SvnMergeEligibilityResult
    {
        internal bool Allowed;
        internal long EligibleCount;
        internal List<long> Revisions = new List<long>();
        internal string Error = string.Empty;
    }

    internal sealed class SvnMergeSnapshotCaptureResult
    {
        internal bool Success;
        internal bool RollbackAvailable;
        internal long EligibleCount;
        internal List<long> Revisions = new List<long>();
        internal string Error = string.Empty;
    }

    internal sealed class SvnCherryPickValidationResult
    {
        internal bool Valid;
        internal SVNMerge.MergeFileResult Preview = new SVNMerge.MergeFileResult();
        internal string CommitMessage = "N/A";
        internal string Error = string.Empty;
    }

    internal sealed class SvnRevisionRange
    {
        internal long Start;
        internal long End;

        internal SvnRevisionRange()
        {
        }

        internal SvnRevisionRange(long start, long end)
        {
            Start = start;
            End = end;
        }

        internal bool IsValid => Start > 0 && End >= Start;

        internal long Count
        {
            get
            {
                if (!IsValid)
                    return 0;

                // End - Start cannot overflow for valid positive revisions.
                return End - Start + 1;
            }
        }

        public override string ToString()
        {
            if (!IsValid)
                return "invalid";

            return Start == End
                ? "r" + Start
                : "r" + Start + ":r" + End;
        }
    }
}
