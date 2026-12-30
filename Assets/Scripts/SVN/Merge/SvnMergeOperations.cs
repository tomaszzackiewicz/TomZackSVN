using System;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Public facade kept for SVNMerge/UI compatibility.
    /// Implementation is split into executor, undo, maintenance,
    /// context, guard, eligibility, command and parser classes.
    ///
    /// The facade is the one place that rejects a null or disposed
    /// SVNMerge before an operation session can be created. Without it,
    /// an operation started after Dispose created a fresh CTS that
    /// nothing would ever cancel.
    /// </summary>
    public static class SvnMergeOperations
    {
        private static bool Reject(SVNMerge merge, string operation)
        {
            if (merge == null)
                return true;

            if (!merge.IsDisposed)
                return false;

            try
            {
                merge.LogWarning(
                    $"[{operation}] SVNMerge is disposed; operation ignored.");
            }
            catch
            {
            }

            return true;
        }

        public static Task ExecuteMergeAsync(
            SVNMerge merge,
            string sourceInput,
            bool isDryRun)
        {
            return Reject(merge, "Merge")
                ? Task.CompletedTask
                : SvnMergeExecutor.ExecuteMergeAsync(merge, sourceInput, isDryRun);
        }

        public static Task CherryPickMergeAsync(
            SVNMerge merge,
            string sourceInput,
            string revisionInput,
            bool isDryRun)
        {
            return Reject(merge, "Cherry-pick")
                ? Task.CompletedTask
                : SvnMergeExecutor.CherryPickMergeAsync(
                    merge, sourceInput, revisionInput, isDryRun);
        }

        public static Task ForceMergeFromTrunkAsync(
            SVNMerge merge,
            string sourceInput = null)
        {
            return Reject(merge, "Force Sync")
                ? Task.CompletedTask
                : SvnMergeExecutor.ForceMergeFromTrunkAsync(merge, sourceInput);
        }

        public static Task UndoLastMergeAsync(
            SVNMerge merge,
            bool autoCommit = false)
        {
            return Reject(merge, "Undo")
                ? Task.CompletedTask
                : SvnMergeUndoOperations.UndoLastMergeAsync(merge, autoCommit);
        }

        public static Task CancelLocalMergeAsync(SVNMerge merge)
        {
            return Reject(merge, "Cancel Local Merge")
                ? Task.CompletedTask
                : SvnMergeUndoOperations.CancelLocalMergeAsync(merge);
        }

        public static Task RevertToHeadAsync(SVNMerge merge)
        {
            return Reject(merge, "Reset to HEAD")
                ? Task.CompletedTask
                : SvnMergeUndoOperations.RevertToHeadAsync(merge);
        }

        public static Task CompareWithTrunkAsync(SVNMerge merge)
        {
            return Reject(merge, "CompareWithTrunk")
                ? Task.CompletedTask
                : SvnMergeMaintenanceOperations.CompareWithTrunkAsync(merge);
        }

        public static Task RepairMergeHistoryAsync(SVNMerge merge)
        {
            return Reject(merge, "RepairMergeHistory")
                ? Task.CompletedTask
                : SvnMergeMaintenanceOperations.RepairMergeHistoryAsync(merge);
        }

        public static Task CancelMergeAsync(SVNMerge merge)
        {
            return merge == null
                ? Task.CompletedTask
                : merge.CancelMerge();
        }

        public static Task<string[]> FetchAvailableBranchesAsync(
            SVNMerge merge,
            bool force = false)
        {
            return Reject(merge, "Branches")
                ? Task.FromResult(Array.Empty<string>())
                : SvnMergeDiscovery.FetchAvailableBranchesAsync(merge, force);
        }

        public static Task<string[]> FetchAvailableTagsAsync(
            SVNMerge merge,
            bool force = false)
        {
            return Reject(merge, "Tags")
                ? Task.FromResult(Array.Empty<string>())
                : SvnMergeDiscovery.FetchAvailableTagsAsync(merge, force);
        }

        public static Task RefreshIfEmptyAsync(SVNMerge merge)
        {
            return Reject(merge, "Discovery")
                ? Task.CompletedTask
                : SvnMergeDiscovery.RefreshIfEmptyAsync(merge);
        }

        public static void InvalidateDiscoveryCache(SVNMerge merge)
        {
            // Static cache invalidation is meaningful even without an
            // instance; Discovery handles a null merge.
            SvnMergeDiscovery.InvalidateCache(merge);
        }
    }
}
