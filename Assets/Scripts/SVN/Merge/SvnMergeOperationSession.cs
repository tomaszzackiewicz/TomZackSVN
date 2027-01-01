using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Owns the per-operation state that used to be repeated in every
    /// public operation: TryStart/End, CancellationTokenSource,
    /// operation anchor and snapshot-session cleanup rules.
    /// </summary>
    internal sealed class SvnMergeOperationSession : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationToken _token;
        private SvnPathSettings _paths;
        private string _expectedRepoPath = string.Empty;
        private int _cleanupStarted;
        private int _disposed;

        internal SVNMerge Merge { get; }
        internal CancellationToken Token => _token;
        internal string OperationDir { get; private set; } = string.Empty;
        internal bool SnapshotSessionStarted { get; set; }

        private SvnMergeOperationSession(SVNMerge merge)
        {
            Merge = merge;
            _cts = new CancellationTokenSource();
            _token = _cts.Token;

            CancellationTokenSource previous =
                Interlocked.Exchange(ref Merge._mergeCts, _cts);

            if (previous != null && !ReferenceEquals(previous, _cts))
            {
                try
                {
                    previous.Dispose();
                }
                catch
                {
                }
            }

            Merge._mergeOperationDir = null;
            Merge._mergeCommandStarted = false;
            Merge._hadLocalChangesBeforeMerge = false;
            Merge._obstructionsJustDeleted = false;
        }

        internal static bool TryBegin(
            SVNMerge merge,
            string busyMessage,
            out SvnMergeOperationSession session)
        {
            session = null;

            if (merge == null)
                return false;

            if (!merge.TryStart())
            {
                merge.LogWarning(
                    string.IsNullOrWhiteSpace(busyMessage)
                        ? "[Merge] Operation already in progress."
                        : busyMessage);
                return false;
            }

            try
            {
                session = new SvnMergeOperationSession(merge);
                return true;
            }
            catch (Exception ex)
            {
                merge.LogWarning(
                    "[Merge] Failed to start operation session: " + ex.Message);

                try
                {
                    merge.End();
                }
                catch
                {
                }

                session = null;
                return false;
            }
        }

        internal void SetContext(SvnMergeContext ctx)
        {
            if (ctx == null)
                return;

            _paths = ctx.Paths;
            _expectedRepoPath = ctx.Wc?.RepoPath ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(ctx.OpDir))
            {
                OperationDir = ctx.OpDir.Trim();
                Merge._mergeOperationDir = OperationDir;
            }

            if (!string.IsNullOrWhiteSpace(ctx.Wc?.WcRootAbsPath))
                Merge._cachedWcRoot = ctx.Wc.WcRootAbsPath.Trim();
        }

        internal void SetOperationDir(string operationDir)
        {
            if (string.IsNullOrWhiteSpace(operationDir))
                return;

            OperationDir = operationDir.Trim();
            Merge._mergeOperationDir = OperationDir;

            if (!Directory.Exists(OperationDir))
                return;

            string wcRoot = SvnMergeContextResolver.TryFindWcRoot(OperationDir);
            if (!string.IsNullOrWhiteSpace(wcRoot))
                Merge._cachedWcRoot = wcRoot;
        }

        internal async Task CleanupAfterCancelAsync()
        {
            if (Interlocked.Exchange(ref _cleanupStarted, 1) != 0)
                return;

            string operationDir = OperationDir;

            if (string.IsNullOrWhiteSpace(operationDir))
            {
                if (Merge._mergeCommandStarted)
                {
                    Merge.LogWarning(
                        "[SafeCleanup] Merge command started, but operation " +
                        "directory is unknown. Nothing was reverted.");
                    return;
                }

                try
                {
                    // Session token is already cancelled here. No merge
                    // command started yet, so resolving the current anchor
                    // for a plain cleanup cannot revert another branch.
                    operationDir = await SvnMergeContextResolver
                        .ResolveOpDirAsync(Merge, CancellationToken.None)
                        .ConfigureAwait(false);

                    SetOperationDir(operationDir);
                }
                catch (Exception ex)
                {
                    Merge.LogWarning(
                        "[SafeCleanup] Could not resolve WC anchor after cancel: " +
                        ex.Message + " Nothing was reverted.");
                    return;
                }
            }

            try
            {
                await SvnMergeGuard
                    .SafeCleanupAfterCancelAsync(
                        Merge, operationDir, _paths, _expectedRepoPath)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Merge.LogWarning("[SafeCleanup] " + ex.Message);
            }
        }

        internal void ClearSnapshotAfterCancel()
        {
            ClearSnapshot();
        }

        internal void ClearSnapshotIfCommandNotStarted()
        {
            if (!Merge._mergeCommandStarted)
                ClearSnapshot();
        }

        private void ClearSnapshot()
        {
            if (!SnapshotSessionStarted)
                return;

            SnapshotSessionStarted = false;
            Merge._snapshotManager?.ClearRollbackSnapshot();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                bool ownsMergeCts =
                    Interlocked.CompareExchange(
                        ref Merge._mergeCts, null, _cts) == _cts;

                if (ownsMergeCts)
                {
                    Merge._hadLocalChangesBeforeMerge = false;
                    Merge._mergeCommandStarted = false;
                    Merge._obstructionsJustDeleted = false;

                    if (string.Equals(
                            Merge._mergeOperationDir,
                            OperationDir,
                            StringComparison.Ordinal))
                    {
                        Merge._mergeOperationDir = null;
                    }
                }
            }
            finally
            {
                try
                {
                    _cts.Dispose();
                }
                catch
                {
                }

                Merge.End();
            }
        }
    }
}
