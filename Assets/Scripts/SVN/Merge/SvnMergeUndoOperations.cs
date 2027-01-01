using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Reverse operations: Undo last merge, Cancel local merge and
    /// Reset to HEAD.
    ///
    /// Safety rules that differ from the original implementation:
    /// - Cancel requires evidence in the local svn:mergeinfo diff that
    ///   the snapshot merge is actually the uncommitted merge. Any
    ///   pending change is no longer treated as proof.
    /// - A reverse merge with conflicts, skipped paths, an SVN error
    ///   or no resulting change does not clear the snapshot and is
    ///   never auto-committed.
    /// - Cancel pressed after the reverse command has finished does
    ///   not revert the completed reverse merge through cleanup.
    /// - Reset to HEAD confirmation is bound to this instance and
    ///   project and uses UTC time, not Unity unscaled time.
    /// </summary>
    internal static class SvnMergeUndoOperations
    {
        private sealed class SnapshotInfo
        {
            internal string Source;
            internal string SourceRepoPath;
            internal string RevisionBeforeText;
            internal string RevisionAfterText;
            internal long RevisionBefore;
            internal long RevisionAfter;
            internal string RevisionList;
            internal List<long> Revisions = new List<long>();
            internal string WorkingCopyUrl;
            internal string Command;
        }

        private sealed class ReverseState
        {
            internal SvnMergeContext Context;
            internal SnapshotInfo Snapshot;
            internal bool CommandStarted;
        }

        private enum EvidenceState
        {
            Found,
            NotFound,
            Error
        }

        private sealed class EvidenceResult
        {
            internal EvidenceState State;
            internal string Error = string.Empty;
        }

        private static readonly object RevertConfirmLock = new object();
        private static SVNMerge _pendingRevertMerge;
        private static string _pendingRevertKey;
        private static DateTime _pendingRevertUtc = DateTime.MinValue;

        internal static async Task UndoLastMergeAsync(
            SVNMerge merge,
            bool autoCommit)
        {
            await RunReverseOperationAsync(merge, false, autoCommit)
                .ConfigureAwait(false);
        }

        internal static async Task CancelLocalMergeAsync(SVNMerge merge)
        {
            await RunReverseOperationAsync(merge, true, false)
                .ConfigureAwait(false);
        }

        private static async Task RunReverseOperationAsync(
            SVNMerge merge,
            bool isCancel,
            bool autoCommit)
        {
            if (merge == null)
                return;

            string operationName =
                isCancel ? "CANCEL LOCAL MERGE" : "UNDO LAST MERGE";

            if (merge._obstructionsJustDeleted)
            {
                merge.LogErrorLocal("[Blocked] Invalid action sequence.");
                merge.LogWarning(
                    "You just deleted tree obstructions (Soft Revert). " +
                    "You MUST click 'Revert to HEAD' or 'Commit' right now.");
                merge.LogWarning(
                    isCancel
                        ? "Do NOT run standard 'Cancel Local Merge' in this state."
                        : "Do NOT run 'Undo Last Merge' in this state.");
                return;
            }

            if (!IsManagerReady(merge, operationName))
                return;

            string workingDir = GetWorkingDir(merge);
            bool obstructionsJustDeleted = merge._obstructionsJustDeleted;
            bool completed = false;
            var state = new ReverseState();

            if (!SvnMergeOperationSession.TryBegin(
                    merge,
                    $"[{operationName}] Another operation is already in progress.",
                    out SvnMergeOperationSession session))
            {
                return;
            }

            using (session)
            {
                try
                {
                    completed = await ExecuteReverseMergeAsync(
                            session,
                            isCancel,
                            autoCommit,
                            workingDir,
                            state)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await HandleReverseCancelAsync(
                            merge,
                            session,
                            isCancel,
                            operationName,
                            state)
                        .ConfigureAwait(false);
                }
                catch (SvnPathException ex)
                {
                    merge.LogErrorLocal($"[{operationName}][Paths] {ex.Message}");
                }
                catch (Exception ex)
                {
                    merge.LogErrorLocal($"[{operationName} Error] {ex.Message}");
                }
            }

            // The session constructor/dispose clears this flag. A failed
            // or blocked operation must not silently forget that tree
            // obstructions were deleted in this project.
            RestoreObstructionFlag(
                merge,
                workingDir,
                obstructionsJustDeleted,
                completed);
        }

        private static async Task<bool> ExecuteReverseMergeAsync(
            SvnMergeOperationSession session,
            bool isCancel,
            bool autoCommit,
            string workingDir,
            ReverseState state)
        {
            SVNMerge merge = session.Merge;
            CancellationToken token = session.Token;
            string operationName =
                isCancel ? "CANCEL LOCAL MERGE" : "UNDO LAST MERGE";

            merge.LogInfo($"========== {operationName} ==========");

            SvnMergeContext ctx = await SvnMergeContextResolver
                .ResolveAsync(merge, token)
                .ConfigureAwait(false);

            session.SetContext(ctx);
            state.Context = ctx;

            if (!ValidateContext(merge, ctx, operationName))
                return false;

            SetCachedWcRootFromAnchor(merge, ctx);
            await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

            if (!ProjectUnchanged(merge, workingDir, operationName))
                return false;

            SnapshotInfo snapshot = LoadAndValidateSnapshot(
                merge,
                ctx,
                operationName);

            if (snapshot == null)
                return false;

            state.Snapshot = snapshot;

            merge.LogInfo($"[{operationName}] Source : {snapshot.Source}");
            merge.LogInfo(
                $"[{operationName}] Range  : r{snapshot.RevisionBefore} -> " +
                $"r{snapshot.RevisionAfter}");
            merge.LogInfo($"[{operationName}] Anchor : {ctx.OpDir}");

            if (snapshot.Revisions.Count > 0)
            {
                merge.LogInfo(
                    $"[{operationName}] Reversing revisions: " +
                    SvnMergeRevisionParser.FormatRevisionSummary(
                        snapshot.Revisions));
            }
            else
            {
                merge.LogWarning(
                    $"[{operationName}] Legacy snapshot without an exact " +
                    "revision list; reversing the stored range.");
            }

            if (string.IsNullOrWhiteSpace(snapshot.WorkingCopyUrl))
            {
                merge.LogWarning(
                    $"[{operationName}] Snapshot has no working-copy URL " +
                    "(legacy snapshot); branch identity cannot be fully verified.");
            }

            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            if (pending == int.MaxValue)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Could not read anchor status; aborting.");
                return false;
            }

            // Undo is only allowed from a clean anchor, so cleanup after
            // a cancelled Undo reverts only the partial reverse merge.
            // Cancel starts from a dirty anchor that may also contain
            // unrelated edits: marking them as pre-existing prevents
            // cleanup from reverting the whole anchor when the user
            // cancels the Cancel operation itself.
            merge._hadLocalChangesBeforeMerge = pending > 0;

            if (isCancel && pending == 0)
            {
                merge.LogWarningBlock(
                    $"{operationName} Blocked",
                    "No uncommitted merge changes in the WC anchor.\n" +
                    "The snapshot merge is already committed or reverted, " +
                    "so there is nothing local to cancel.\n" +
                    "Use 'Undo Last Merge' if you want to reverse a committed merge.");
                return false;
            }

            if (!isCancel && pending > 0)
            {
                merge.LogWarningBlock(
                    $"{operationName} Blocked",
                    "Working copy anchor contains uncommitted changes.\n" +
                    "Commit, revert, or otherwise clear the changes before continuing.");
                return false;
            }

            if (isCancel)
            {
                EvidenceResult evidence = await CheckLocalMergeEvidenceAsync(
                        merge,
                        ctx,
                        snapshot,
                        token,
                        requireAllRevisions: true)
                    .ConfigureAwait(false);

                if (evidence.State != EvidenceState.Found)
                {
                    merge.LogWarningBlock(
                        $"{operationName} Blocked",
                        evidence.State == EvidenceState.Error
                            ? "Could not verify the local mergeinfo diff: " +
                              evidence.Error + "\nSnapshot was NOT cleared."
                            : "Pending changes exist, but the local " +
                              "svn:mergeinfo diff does not show the snapshot " +
                              "merge as an uncommitted merge.\n" +
                              "The pending changes may be unrelated edits, or " +
                              "the snapshot merge may already be committed.\n" +
                              "Snapshot was NOT cleared. Use 'Undo Last Merge' " +
                              "for a committed merge, or 'Revert to HEAD' to " +
                              "discard all local changes.");
                    return false;
                }
            }

            if (!await SvnMergeContextResolver
                    .RepositoriesMatchAsync(ctx, snapshot.Source, token)
                    .ConfigureAwait(false))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Source repository UUID mismatch " +
                    "or unavailable; aborting.");
                return false;
            }

            if (!await SvnMergeGuard.EnsureAncestryAsync(
                    merge,
                    ctx,
                    snapshot.SourceRepoPath,
                    operationName,
                    token)
                    .ConfigureAwait(false))
            {
                return false;
            }

            if (!await RefreshContextAfterAncestryAsync(
                    merge,
                    session,
                    ctx,
                    snapshot,
                    operationName,
                    token)
                    .ConfigureAwait(false))
            {
                return false;
            }

            if (isCancel)
            {
                if (!ProjectUnchanged(merge, workingDir, operationName))
                    return false;

                return await ExecuteCancelByRevertAsync(
                        merge,
                        ctx,
                        snapshot,
                        operationName,
                        state,
                        token)
                    .ConfigureAwait(false);
            }

            {
                await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                        merge,
                        ctx.OpDir,
                        token,
                        $"{operationName} Update")
                    .ConfigureAwait(false);

                int pendingAfterUpdate = await SvnMergeGuard
                    .CountPendingChangesAsync(ctx.OpDir, token)
                    .ConfigureAwait(false);

                if (pendingAfterUpdate != 0)
                {
                    merge.LogWarningBlock(
                        $"{operationName} Blocked",
                        pendingAfterUpdate == int.MaxValue
                            ? "Could not read anchor status after update."
                            : "Update left uncommitted changes in the anchor.\n" +
                              "Clear them before Undo.");
                    return false;
                }

                EvidenceResult committedEvidence =
                    await CheckCommittedMergeEvidenceAsync(
                            ctx,
                            snapshot,
                            token)
                        .ConfigureAwait(false);

                if (committedEvidence.State == EvidenceState.Error)
                {
                    merge.LogWarningBlock(
                        $"{operationName} Blocked",
                        "Could not verify committed svn:mergeinfo: " +
                        committedEvidence.Error +
                        "\nSnapshot was NOT cleared.");
                    return false;
                }

                if (committedEvidence.State != EvidenceState.Found)
                {
                    merge.LogWarningBlock(
                        $"{operationName} Blocked",
                        "The snapshot revisions are not present in the " +
                        "committed svn:mergeinfo of this working copy.\n" +
                        "The merge was already undone, was never committed, " +
                        "or the snapshot is stale.\n" +
                        "Stale snapshot was cleared; nothing was reverse-merged.");
                    ClearSnapshotAndVerify(merge, operationName);
                    return false;
                }
            }

            if (!ProjectUnchanged(merge, workingDir, operationName))
                return false;

            state.CommandStarted = true;
            merge._mergeCommandStarted = true;

            string output = await RunReverseCommandAsync(
                    merge,
                    ctx,
                    snapshot,
                    isCancel,
                    operationName,
                    token)
                .ConfigureAwait(false);

            if (output == null)
            {
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            // The reverse command has finished. A cancel requested at
            // this point must not send the completed result through
            // cleanup/revert; process and report the actual outcome.
            if (token.IsCancellationRequested)
            {
                merge.LogWarning(
                    $"[{operationName}] Cancel arrived after the reverse " +
                    "merge command finished; processing its result.");
            }

            SVNMerge.MergeFileResult parsed =
                SvnMergeOutputParser.Parse(output) ??
                new SVNMerge.MergeFileResult();

            if (parsed.Conflicts > 0 ||
                parsed.HasTreeConflicts ||
                parsed.Skipped > 0)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Reverse merge did not complete cleanly " +
                    $"(Conflicts: {parsed.Conflicts}, " +
                    $"Tree: {parsed.HasTreeConflicts}, " +
                    $"Skipped: {parsed.Skipped}).");
                merge.LogWarning(
                    "Snapshot was NOT cleared. Resolve the result manually, " +
                    "then commit or use 'Revert to HEAD'.");

                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            int pendingAfter = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, CancellationToken.None)
                .ConfigureAwait(false);

            bool applied = parsed.RealChanges > 0 || parsed.MergeInfoUpdated;

            if (!applied && isCancel)
            {
                EvidenceResult evidenceAfter =
                    await CheckLocalMergeEvidenceAsync(
                            merge,
                            ctx,
                            snapshot,
                            CancellationToken.None,
                            requireAllRevisions: false)
                        .ConfigureAwait(false);

                applied =
                    evidenceAfter.State == EvidenceState.NotFound &&
                    pendingAfter != int.MaxValue &&
                    pendingAfter < pending;
            }
            else if (!applied && !isCancel)
            {
                applied = pendingAfter > 0 && pendingAfter != int.MaxValue;
            }

            if (!applied)
            {
                merge.LogWarningBlock(
                    $"{operationName} Produced No Changes",
                    "The reverse merge reported no file or mergeinfo changes.\n" +
                    "The snapshot merge may already be reversed or may not " +
                    "be present in this working copy.\n" +
                    "Snapshot was NOT cleared and nothing was auto-committed.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (pendingAfter == int.MaxValue)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Reverse merge ran, but anchor status " +
                    "could not be read. Snapshot was NOT cleared; verify the " +
                    "working copy manually.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (isCancel)
            {
                if (pendingAfter > 0)
                {
                    EvidenceResult evidenceAfter =
                        await CheckLocalMergeEvidenceAsync(
                                merge,
                                ctx,
                                snapshot,
                                CancellationToken.None,
                                requireAllRevisions: false)
                            .ConfigureAwait(false);

                    if (evidenceAfter.State != EvidenceState.NotFound)
                    {
                        merge.LogWarningBlock(
                            $"{operationName} Incomplete",
                            evidenceAfter.State == EvidenceState.Error
                                ? "Could not verify whether the local merge " +
                                  "was fully cancelled: " + evidenceAfter.Error
                                : "The snapshot merge is still present in " +
                                  "the local svn:mergeinfo diff." +
                                  "\nSnapshot was NOT cleared.");
                        await RefreshAfterOperationAsync(merge)
                            .ConfigureAwait(false);
                        return false;
                    }

                    merge.LogWarning(
                        $"[{operationName}] Local merge cancelled, but " +
                        $"{pendingAfter} unrelated pending change(s) remain.");
                }

                ClearSnapshotAndVerify(merge, operationName);
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);

                merge.LogSuccessBlock(
                    $"{operationName} Complete",
                    $"Successfully cancelled local merge of {snapshot.Source}");
                return true;
            }

            if (pendingAfter == 0)
            {
                merge.LogWarningBlock(
                    $"{operationName} Result Is Ambiguous",
                    "The reverse merge reported changes, but the anchor is " +
                    "clean afterwards.\nSnapshot was NOT cleared; verify " +
                    "whether the reverse merge was already committed or reverted.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (autoCommit)
            {
                if (token.IsCancellationRequested)
                {
                    merge.LogWarning(
                        $"[{operationName}] Reverse merge is present locally, " +
                        "but auto-commit was not started because cancel was " +
                        "requested. Snapshot was NOT cleared.");
                    await RefreshAfterOperationAsync(merge)
                        .ConfigureAwait(false);
                    return false;
                }

                if (!ProjectUnchanged(merge, workingDir, operationName))
                {
                    await RefreshAfterOperationAsync(merge)
                        .ConfigureAwait(false);
                    return false;
                }

                bool committed = await TryAutoCommitReverseAsync(
                        merge,
                        ctx,
                        snapshot,
                        operationName)
                    .ConfigureAwait(false);

                if (!committed)
                {
                    await RefreshAfterOperationAsync(merge)
                        .ConfigureAwait(false);
                    return false;
                }
            }
            else
            {
                merge.LogWarning(
                    $"[{operationName}] Reverse merge changes are uncommitted. " +
                    "Review and commit them manually. " +
                    "Snapshot was kept: if you revert these changes, " +
                    "Undo can be run again; after you commit them, " +
                    "the next Undo attempt will detect the stale " +
                    "snapshot from mergeinfo and clear it.");
            }

            if (autoCommit)
                ClearSnapshotAndVerify(merge, operationName);
            await RefreshAfterOperationAsync(merge).ConfigureAwait(false);

            merge.LogSuccessBlock(
                $"{operationName} Complete",
                $"Successfully reverted merge of {snapshot.Source}");
            return true;
        }

        // Cancel of an uncommitted merge must not use a reverse merge:
        // SVN then removes the local mergeinfo but leaves replaced or
        // added-with-history files untouched, producing a state that
        // looks cancelled in mergeinfo while merged content remains.
        // Reverting exactly the paths changed by the snapshot revisions
        // (plus mergeinfo on the root and parent directories) restores
        // the pre-merge working copy and preserves unrelated edits on
        // other paths. File names are never written to the UI log.
        private static async Task<bool> ExecuteCancelByRevertAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            SnapshotInfo snapshot,
            string operationName,
            ReverseState state,
            CancellationToken token)
        {
            List<string> changedPaths;
            try
            {
                changedPaths = await GetSourceChangedPathsAsync(
                        ctx,
                        snapshot,
                        token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                merge.LogWarningBlock(
                    $"{operationName} Blocked",
                    "Could not list paths changed by the snapshot " +
                    "revisions: " + ex.Message +
                    "\nSnapshot was NOT cleared.");
                return false;
            }

            merge.LogInfo(
                $"[{operationName}] Reverting {changedPaths.Count} " +
                "merge path(s) and local mergeinfo.");

            state.CommandStarted = true;
            merge._mergeCommandStarted = true;

            var parentPaths = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase) { "." };

            foreach (string path in changedPaths)
            {
                string parent = path;
                int slash;
                while ((slash = parent.LastIndexOf('/')) > 0)
                {
                    parent = parent.Substring(0, slash);
                    parentPaths.Add(parent);
                }
            }

            string revertError = await RunRevertAsync(
                    ctx.OpDir,
                    parentPaths.ToList(),
                    depthInfinity: false,
                    token)
                .ConfigureAwait(false);

            if (revertError == null && changedPaths.Count > 0)
            {
                revertError = await RunRevertAsync(
                        ctx.OpDir,
                        changedPaths,
                        depthInfinity: true,
                        token)
                    .ConfigureAwait(false);
            }

            if (revertError != null)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Revert failed: {revertError}");
                merge.LogWarning("Snapshot was NOT cleared.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            int pendingAfter = await SvnMergeGuard
                .CountPendingChangesAsync(
                    ctx.OpDir,
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (pendingAfter == int.MaxValue)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Revert ran, but anchor status " +
                    "could not be read. Snapshot was NOT cleared.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (pendingAfter > 0)
            {
                List<string> pendingAfterLines =
                    await GetPendingStatusLinesAsync(
                            ctx.OpDir,
                            CancellationToken.None)
                        .ConfigureAwait(false);

                var mergePaths = new HashSet<string>(
                    changedPaths.Concat(parentPaths),
                    StringComparer.OrdinalIgnoreCase);

                int leftover = pendingAfterLines.Count(line =>
                    mergePaths.Contains(StatusPath(line)));

                if (leftover > 0)
                {
                    merge.LogWarningBlock(
                        $"{operationName} Incomplete",
                        $"{leftover} merge path(s) are still pending " +
                        "after revert.\nDo NOT commit this state. " +
                        "Use 'Revert to HEAD'.\n" +
                        "Snapshot was NOT cleared.");
                    await RefreshAfterOperationAsync(merge)
                        .ConfigureAwait(false);
                    return false;
                }

                merge.LogWarning(
                    $"[{operationName}] Local merge cancelled, but " +
                    $"{pendingAfter} unrelated pending change(s) remain.");
            }

            ClearSnapshotAndVerify(merge, operationName);
            await RefreshAfterOperationAsync(merge).ConfigureAwait(false);

            merge.LogSuccessBlock(
                $"{operationName} Complete",
                $"Successfully cancelled local merge of {snapshot.Source}");
            return true;
        }

        private static async Task<string> RunRevertAsync(
            string operationDir,
            List<string> paths,
            bool depthInfinity,
            CancellationToken token)
        {
            const int chunkSize = 50;

            for (int start = 0; start < paths.Count; start += chunkSize)
            {
                List<string> chunk = paths
                    .Skip(start)
                    .Take(chunkSize)
                    .ToList();

                string command =
                    "revert --non-interactive " +
                    (depthInfinity
                        ? "--depth=infinity "
                        : "--depth=empty ") +
                    "-- " +
                    string.Join(
                        " ",
                        chunk.Select(
                            SvnMergeUrlResolver.EscapeSvnArg));

                string output = await SvnRunner.RunAsync(
                        command,
                        operationDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                string svnError =
                    SvnMergeCommandRunner.ExtractSvnError(output);

                if (!string.IsNullOrEmpty(svnError))
                    return svnError;
            }

            return null;
        }

        private static async Task<List<string>> GetSourceChangedPathsAsync(
            SvnMergeContext ctx,
            SnapshotInfo snapshot,
            CancellationToken token)
        {
            var revisions = new List<long>();

            if (snapshot.Revisions.Count > 0)
            {
                revisions.AddRange(snapshot.Revisions);
            }
            else
            {
                for (long revision = snapshot.RevisionBefore + 1;
                     revision <= snapshot.RevisionAfter;
                     revision++)
                {
                    revisions.Add(revision);
                }
            }

            string sourcePrefix = "/" + snapshot.SourceRepoPath + "/";
            var changedPaths = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            foreach (long revision in revisions)
            {
                string output = await SvnRunner.RunAsync(
                        $"log -v -r {revision} " +
                        SvnMergeUrlResolver.EscapeSvnArg(snapshot.Source) +
                        " --non-interactive",
                        ctx.OpDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                string svnError =
                    SvnMergeCommandRunner.ExtractSvnError(output);

                if (!string.IsNullOrEmpty(svnError))
                    throw new InvalidOperationException(svnError);

                foreach (string rawLine in (output ?? string.Empty).Split(
                             new[] { '\r', '\n' },
                             StringSplitOptions.None))
                {
                    string line = rawLine.TrimEnd();

                    if (line.Length < 6 ||
                        line[0] != ' ' || line[1] != ' ' || line[2] != ' ' ||
                        !"AMDR".Contains(line[3]) ||
                        line[4] != ' ')
                    {
                        continue;
                    }

                    string repoPath = line.Substring(5).Trim();

                    int copyFrom = repoPath.IndexOf(
                        " (from ",
                        StringComparison.Ordinal);
                    if (copyFrom > 0)
                        repoPath = repoPath.Substring(0, copyFrom).Trim();

                    if (!repoPath.StartsWith(
                            sourcePrefix,
                            StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string relativePath = repoPath
                        .Substring(sourcePrefix.Length)
                        .Trim('/');

                    if (relativePath.Length == 0 ||
                        relativePath.Split('/').Any(
                            segment => segment == ".."))
                    {
                        continue;
                    }

                    changedPaths.Add(relativePath);
                }
            }

            return changedPaths
                .OrderByDescending(path => path.Count(c => c == '/'))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static SnapshotInfo LoadAndValidateSnapshot(
            SVNMerge merge,
            SvnMergeContext ctx,
            string operationName)
        {
            merge._snapshotManager.LoadFromFile();

            if (!merge._snapshotManager.HasRollbackPoint)
            {
                merge.LogWarning(
                    $"[{operationName}] No rollback point available. " +
                    "Perform a merge first.");
                return null;
            }

            string source = merge._snapshotManager.LastMergeSource?.Trim();
            string revisionBeforeText =
                merge._snapshotManager.LastMergeRevisionBefore?.Trim();
            string revisionAfterText =
                merge._snapshotManager.LastMergeRevisionAfter?.Trim();
            string revisionList =
                merge._snapshotManager.LastMergeRevisionList?.Trim();
            string workingCopyUrl =
                merge._snapshotManager.LastMergeWorkingCopyUrl?.Trim();

            if (string.IsNullOrWhiteSpace(source) ||
                !long.TryParse(
                    revisionBeforeText,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long revisionBefore) ||
                !long.TryParse(
                    revisionAfterText,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out long revisionAfter) ||
                revisionBefore < 0 ||
                revisionAfter <= revisionBefore)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Stored rollback snapshot is invalid; aborting.");
                return null;
            }

            if (!string.IsNullOrWhiteSpace(workingCopyUrl) &&
                !UrlsEqual(ctx.CurrentUrl, workingCopyUrl))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Rollback point belongs to a different branch; aborting.");
                merge.LogWarning($"Snapshot branch : {workingCopyUrl}");
                merge.LogWarning($"Current branch  : {ctx.CurrentUrl ?? "(unknown)"}");
                merge.LogWarning(
                    "If you are using an anchor, make sure it matches the one used during the merge.");
                return null;
            }

            string sourceRepoPath = SvnMergeContextResolver
                .RepoPathFromUrl(source, ctx.RepoRoot);

            if (string.IsNullOrWhiteSpace(sourceRepoPath))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Snapshot source is outside the " +
                    "current repository root or is the repository root itself; aborting.");
                merge.LogWarning($"Source    : {source}");
                merge.LogWarning($"Repo root : {ctx.RepoRoot}");
                return null;
            }

            if (string.Equals(
                    sourceRepoPath,
                    ctx.Wc?.RepoPath,
                    StringComparison.Ordinal))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Snapshot source is the current " +
                    "working-copy path; aborting.");
                return null;
            }

            if (!SvnLayoutResolver.IsMergeSourceRoot(
                    sourceRepoPath, ctx.Paths))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Snapshot source is not a " +
                    "trunk/branch/tag root; aborting. " +
                    SvnLayoutResolver.DescribeOperationRootProblem(
                        sourceRepoPath, ctx.Paths));
                return null;
            }

            var snapshot = new SnapshotInfo
            {
                Source = source.TrimEnd('/'),
                SourceRepoPath = sourceRepoPath.Trim('/'),
                RevisionBeforeText = revisionBeforeText,
                RevisionAfterText = revisionAfterText,
                RevisionBefore = revisionBefore,
                RevisionAfter = revisionAfter,
                RevisionList = revisionList,
                WorkingCopyUrl = workingCopyUrl
            };

            if (!string.IsNullOrWhiteSpace(revisionList))
            {
                snapshot.Revisions =
                    SvnMergeRevisionParser.ParseStoredRevisionList(revisionList);

                if (snapshot.Revisions.Count == 0 ||
                    snapshot.Revisions.Any(revision =>
                        revision <= revisionBefore ||
                        revision > revisionAfter))
                {
                    merge.LogErrorLocal(
                        $"[{operationName}] Stored revision list " +
                        $"'{revisionList}' is invalid; aborting.");
                    merge.LogWarning(
                        "Snapshot was NOT cleared. Fix or delete the snapshot " +
                        "file manually instead of reverse-merging a guessed range.");
                    return null;
                }
            }

            try
            {
                snapshot.Command = BuildReverseCommand(snapshot);
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Could not build reverse merge command: " +
                    ex.Message);
                return null;
            }

            return snapshot;
        }

        private static string BuildReverseCommand(SnapshotInfo snapshot)
        {
            if (snapshot.Revisions != null && snapshot.Revisions.Count > 0)
            {
                return SvnMergeCommandRunner.BuildReverseRevisionCommand(
                    snapshot.Revisions,
                    snapshot.Source);
            }

            return
                $"merge -r {snapshot.RevisionAfter}:{snapshot.RevisionBefore} " +
                $"{SvnMergeUrlResolver.EscapeSvnArg(snapshot.Source)} " +
                "--non-interactive --accept postpone";
        }

        private static async Task<string> RunReverseCommandAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            SnapshotInfo snapshot,
            bool isCancel,
            string operationName,
            CancellationToken token)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                merge.LogInfo(
                    $"[{operationName}] Executing: svn {snapshot.Command}");

                string output;

                try
                {
                    output = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                            merge,
                            snapshot.Command,
                            ctx.OpDir,
                            true,
                            token,
                            operationName)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    bool retry = await TryHandleMixedRevisionRetryAsync(
                            merge,
                            ctx,
                            isCancel,
                            operationName,
                            attempt,
                            ex,
                            null,
                            token)
                        .ConfigureAwait(false);

                    if (retry)
                        continue;

                    LogReverseCommandException(
                        merge,
                        operationName,
                        isCancel,
                        ex);
                    return null;
                }

                string svnError =
                    SvnMergeCommandRunner.ExtractSvnError(output);

                if (string.IsNullOrEmpty(svnError))
                    return output ?? string.Empty;

                var outputException =
                    new InvalidOperationException(output ?? svnError);

                bool retryAfterOutput =
                    await TryHandleMixedRevisionRetryAsync(
                            merge,
                            ctx,
                            isCancel,
                            operationName,
                            attempt,
                            outputException,
                            output,
                            token)
                        .ConfigureAwait(false);

                if (retryAfterOutput)
                    continue;

                LogReverseCommandException(
                    merge,
                    operationName,
                    isCancel,
                    outputException);
                return null;
            }

            return null;
        }

        private static async Task<bool> TryHandleMixedRevisionRetryAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            bool isCancel,
            string operationName,
            int attempt,
            Exception exception,
            string output,
            CancellationToken token)
        {
            if (!SvnMergeCommandRunner.IsMixedRevisionError(exception))
                return false;

            if (isCancel)
            {
                // Updating a dirty local merge to HEAD would mix new
                // repository changes into the merge being cancelled.
                return false;
            }

            if (attempt != 0)
                return false;

            if (!string.IsNullOrWhiteSpace(output))
            {
                SVNMerge.MergeFileResult parsed =
                    SvnMergeOutputParser.Parse(output);

                if (parsed != null &&
                    (parsed.RealChanges > 0 ||
                     parsed.MergeInfoUpdated ||
                     parsed.Conflicts > 0 ||
                     parsed.HasTreeConflicts ||
                     parsed.Skipped > 0))
                {
                    merge.LogWarning(
                        $"[{operationName}] Mixed-revision error arrived " +
                        "after partial reverse changes; not retrying.");
                    return false;
                }
            }

            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            if (pending != 0)
            {
                merge.LogWarning(
                    $"[{operationName}] Mixed-revision retry blocked: " +
                    "anchor is not clean.");
                return false;
            }

            merge.LogWarning(
                $"[{operationName}] Mixed-revision detected; retrying after update.");

            try
            {
                await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                        merge,
                        ctx.OpDir,
                        token,
                        $"{operationName} Retry Update")
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Retry update failed: {ex.Message}");
                return false;
            }

            int pendingAfterUpdate = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            return pendingAfterUpdate == 0;
        }

        private static void LogReverseCommandException(
            SVNMerge merge,
            string operationName,
            bool isCancel,
            Exception exception)
        {
            if (SvnMergeCommandRunner.IsTreeConflictError(exception))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Operation blocked by tree conflicts.");
                merge.LogWarning(
                    "SVN cannot safely undo a merge that created tree conflicts.");
                merge.LogWarning(
                    "Resolve the tree obstructions or use 'Revert to HEAD'.");
                merge.LogWarning("Snapshot was NOT cleared.");
                return;
            }

            if (SvnMergeCommandRunner.IsAncestryError(exception))
            {
                SvnMergeGuard.LogAncestryFailure(
                    merge,
                    operationName,
                    exception);
                merge.LogWarning("Snapshot was NOT cleared.");
                return;
            }

            if (SvnMergeCommandRunner.IsMixedRevisionError(exception))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Mixed-revision working copy: " +
                    exception.Message);
                merge.LogWarning(
                    isCancel
                        ? "Cancel was not retried after update, because " +
                          "updating would mix HEAD changes into the local merge. " +
                          "Resolve manually or use 'Revert to HEAD'."
                        : "Update the anchor manually and try again.");
                merge.LogWarning("Snapshot was NOT cleared.");
                return;
            }

            merge.LogErrorLocal(
                $"[{operationName}] SVN reported an error: {exception.Message}");
            merge.LogWarning("Snapshot was NOT cleared.");
        }

        private static async Task<bool> TryAutoCommitReverseAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            SnapshotInfo snapshot,
            string operationName)
        {
            string message =
                $"Undo merge from {snapshot.Source} " +
                $"(r{snapshot.RevisionBefore}->r{snapshot.RevisionAfter})";

            string command =
                $"commit . -m {SvnMergeUrlResolver.EscapeSvnArg(message)} " +
                "--no-unlock --non-interactive";

            merge.LogInfo($"[{operationName}] Executing: svn {command}");

            string output;

            try
            {
                // Once commit starts, cancelling the local process cannot
                // reliably tell whether the repository commit happened.
                // Let this bounded step finish and verify the result.
                output = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                        merge,
                        command,
                        ctx.OpDir,
                        true,
                        CancellationToken.None,
                        $"{operationName} Commit")
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Commit failed: {ex.Message}");
                merge.LogWarning(
                    "Reverse merge changes remain local. Snapshot was NOT cleared.");
                return false;
            }

            long committedRevision = ParseCommittedRevision(output);
            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            int pendingAfterCommit = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, CancellationToken.None)
                .ConfigureAwait(false);

            if (committedRevision > 0)
            {
                merge.LogSuccess(
                    $"[{operationName}] Changes committed automatically " +
                    $"as r{committedRevision}.");

                if (pendingAfterCommit > 0 &&
                    pendingAfterCommit != int.MaxValue)
                {
                    merge.LogWarning(
                        $"[{operationName}] {pendingAfterCommit} pending " +
                        "change(s) remain after commit; review them manually.");
                }

                return true;
            }

            if (string.IsNullOrEmpty(svnError) && pendingAfterCommit == 0)
            {
                merge.LogWarning(
                    $"[{operationName}] Commit produced no revision number, " +
                    "but the anchor is clean; treating the reverse merge as committed.");
                return true;
            }

            merge.LogErrorLocal(
                $"[{operationName}] Commit failed or could not be verified: " +
                (string.IsNullOrWhiteSpace(output)
                    ? "(no output)"
                    : output.Trim()));
            merge.LogWarning(
                "Reverse merge changes may still be local. Snapshot was NOT cleared.");
            return false;
        }

        private static long ParseCommittedRevision(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return 0;

            const string marker = "Committed revision ";
            int index = output.IndexOf(
                marker,
                StringComparison.OrdinalIgnoreCase);

            if (index < 0)
                return 0;

            int start = index + marker.Length;
            int end = start;

            while (end < output.Length && char.IsDigit(output[end]))
                end++;

            if (end == start)
                return 0;

            return long.TryParse(
                output.Substring(start, end - start),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out long revision)
                ? revision
                : 0;
        }

        private static async Task<List<string>> GetPendingStatusLinesAsync(
            string operationDir,
            CancellationToken token)
        {
            var lines = new List<string>();

            try
            {
                string status = await SvnRunner.RunAsync(
                        "status --depth=infinity -q --non-interactive",
                        operationDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                foreach (string line in (status ?? string.Empty).Split(
                             new[] { '\r', '\n' },
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Length < 8)
                        continue;

                    char c0 = line[0];
                    char c1 = line[1];

                    if ((c0 == 'X' || c0 == 'I' || c0 == '?') &&
                        c1 == ' ' &&
                        line[6] != 'C')
                    {
                        continue;
                    }

                    if (c0 != ' ' || c1 != ' ' || line[6] == 'C')
                        lines.Add(line.TrimEnd());
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Diagnostic only; pending count already validated state.
            }

            return lines;
        }

        private static string StatusPath(string statusLine)
        {
            if (string.IsNullOrEmpty(statusLine) || statusLine.Length <= 8)
                return string.Empty;

            return statusLine.Substring(8).Trim().Replace('\\', '/');
        }

        private static async Task<EvidenceResult> CheckLocalMergeEvidenceAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            SnapshotInfo snapshot,
            CancellationToken token,
            bool requireAllRevisions)
        {
            string output;

            try
            {
                output = await SvnRunner.RunAsync(
                        "diff --properties-only --depth empty --non-interactive .",
                        ctx.OpDir,
                        false,
                        token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new EvidenceResult
                {
                    State = EvidenceState.Error,
                    Error = ex.Message
                };
            }

            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                return new EvidenceResult
                {
                    State = EvidenceState.Error,
                    Error = svnError
                };
            }

            var added = new List<SvnRevisionRange>();
            var removed = new List<SvnRevisionRange>();
            bool inMergeInfo = false;

            foreach (string rawLine in (output ?? string.Empty).Split(
                         new[] { '\r', '\n' },
                         StringSplitOptions.None))
            {
                string line = rawLine.TrimEnd();

                if (line.StartsWith("Index:", StringComparison.Ordinal) ||
                    line.StartsWith(
                        "Property changes on:",
                        StringComparison.Ordinal))
                {
                    inMergeInfo = false;
                    continue;
                }

                if (line.StartsWith("Added:", StringComparison.Ordinal) ||
                    line.StartsWith("Modified:", StringComparison.Ordinal) ||
                    line.StartsWith("Deleted:", StringComparison.Ordinal))
                {
                    inMergeInfo = line.IndexOf(
                        "svn:mergeinfo",
                        StringComparison.Ordinal) >= 0;
                    continue;
                }

                if (!inMergeInfo || line.Length < 2)
                    continue;

                // svn diff prints mergeinfo changes in two forms:
                //   +/branches/Asuka:318-321        (property added)
                //   Merged /branches/Asuka:r318-321 (property modified)
                //   Reverse-merged /branches/Asuka:r318-321
                string trimmed = line.Trim();
                char sign;
                string candidate;

                if (trimmed.StartsWith("Merged ", StringComparison.Ordinal))
                {
                    sign = '+';
                    candidate = trimmed.Substring("Merged ".Length).Trim();
                }
                else if (trimmed.StartsWith(
                             "Reverse-merged ",
                             StringComparison.Ordinal))
                {
                    sign = '-';
                    candidate = trimmed
                        .Substring("Reverse-merged ".Length)
                        .Trim();
                }
                else
                {
                    sign = line[0];

                    if (sign != '+' && sign != '-')
                        continue;

                    candidate = line.Substring(1).Trim();
                }

                if (!candidate.StartsWith("/", StringComparison.Ordinal))
                    continue;

                if (!TryParseMergeInfoLine(
                        candidate,
                        out string repoPath,
                        out List<SvnRevisionRange> ranges))
                {
                    if (candidate.IndexOf(
                            snapshot.SourceRepoPath,
                            StringComparison.Ordinal) >= 0)
                    {
                        return new EvidenceResult
                        {
                            State = EvidenceState.Error,
                            Error = "unparseable svn:mergeinfo line: " + candidate
                        };
                    }

                    continue;
                }

                if (!string.Equals(
                        repoPath,
                        snapshot.SourceRepoPath,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                if (sign == '+')
                    added.AddRange(ranges);
                else
                    removed.AddRange(ranges);
            }

            if (added.Count == 0)
            {
                return new EvidenceResult { State = EvidenceState.NotFound };
            }

            // Before Cancel, every exact snapshot revision must be
            // newly added by the local merge; "any" would let Cancel
            // reverse revisions already committed in mergeinfo.
            // After Cancel, the opposite question is asked: does any
            // snapshot revision still remain in the local diff?
            bool found = snapshot.Revisions.Count > 0
                ? (requireAllRevisions
                    ? snapshot.Revisions.All(revision =>
                        SvnMergeRevisionParser.RevisionRangesContain(added, revision) &&
                        !SvnMergeRevisionParser.RevisionRangesContain(removed, revision))
                    : snapshot.Revisions.Any(revision =>
                        SvnMergeRevisionParser.RevisionRangesContain(added, revision) &&
                        !SvnMergeRevisionParser.RevisionRangesContain(removed, revision)))
                : RangeIntervalHasNewRevision(
                    added,
                    removed,
                    snapshot.RevisionBefore + 1,
                    snapshot.RevisionAfter);

            return new EvidenceResult
            {
                State = found ? EvidenceState.Found : EvidenceState.NotFound
            };
        }

        private static async Task<EvidenceResult>
            CheckCommittedMergeEvidenceAsync(
                SvnMergeContext ctx,
                SnapshotInfo snapshot,
                CancellationToken token)
        {
            string output;

            try
            {
                output = await SvnRunner.RunAsync(
                        "mergeinfo --show-revs merged " +
                        SvnMergeUrlResolver.EscapeSvnArg(snapshot.Source) +
                        " . --non-interactive",
                        ctx.OpDir,
                        false,
                        token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new EvidenceResult
                {
                    State = EvidenceState.Error,
                    Error = ex.Message
                };
            }

            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                return new EvidenceResult
                {
                    State = EvidenceState.Error,
                    Error = svnError
                };
            }

            List<SvnRevisionRange> merged =
                SvnMergeRevisionParser.ParseRevisionRanges(output);

            bool found = snapshot.Revisions.Count > 0
                ? snapshot.Revisions.All(revision =>
                    SvnMergeRevisionParser.RevisionRangesContain(
                        merged, revision))
                : merged.Any(range =>
                    range.End > snapshot.RevisionBefore &&
                    range.Start <= snapshot.RevisionAfter);

            return new EvidenceResult
            {
                State = found ? EvidenceState.Found : EvidenceState.NotFound
            };
        }

        private static bool RangeIntervalHasNewRevision(
            List<SvnRevisionRange> added,
            List<SvnRevisionRange> removed,
            long intervalStart,
            long intervalEnd)
        {
            foreach (SvnRevisionRange range in added)
            {
                long cursor = Math.Max(range.Start, intervalStart);
                long end = Math.Min(range.End, intervalEnd);

                if (cursor > end)
                    continue;

                foreach (SvnRevisionRange removedRange in removed
                             .OrderBy(item => item.Start))
                {
                    if (removedRange.End < cursor)
                        continue;

                    if (removedRange.Start > cursor)
                        return true;

                    cursor = Math.Max(cursor, removedRange.End + 1);

                    if (cursor > end)
                        break;
                }

                if (cursor <= end)
                    return true;
            }

            return false;
        }

        private static bool TryParseMergeInfoLine(
            string candidate,
            out string repoPath,
            out List<SvnRevisionRange> ranges)
        {
            repoPath = null;
            ranges = null;

            if (string.IsNullOrWhiteSpace(candidate))
                return false;

            for (int colon = candidate.Length - 1; colon > 0; colon--)
            {
                if (candidate[colon] != ':')
                    continue;

                string suffix = candidate.Substring(colon + 1).Trim();

                if (suffix.Length == 0 ||
                    suffix.Any(character =>
                        !char.IsDigit(character) &&
                        character != '-' &&
                        character != ',' &&
                        character != '*' &&
                        character != 'r' &&
                        character != 'R' &&
                        character != ' '))
                {
                    continue;
                }

                List<SvnRevisionRange> parsed =
                    SvnMergeRevisionParser.ParseRevisionRanges(suffix);

                if (parsed.Count == 0)
                    continue;

                string path = candidate.Substring(0, colon).Trim();

                if (!path.StartsWith("/", StringComparison.Ordinal))
                    continue;

                repoPath = NormalizeRepoPath(path);
                ranges = parsed;
                return !string.IsNullOrWhiteSpace(repoPath);
            }

            return false;
        }

        private static string NormalizeRepoPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            return string.Join(
                "/",
                path.Trim()
                    .Replace('\\', '/')
                    .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(segment =>
                    {
                        try
                        {
                            return Uri.UnescapeDataString(segment);
                        }
                        catch
                        {
                            return segment;
                        }
                    }));
        }

        private static async Task HandleReverseCancelAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            bool isCancel,
            string operationName,
            ReverseState state)
        {
            merge.LogWarning($"[{operationName}] Cancelled by user.");

            bool commandStarted =
                state.CommandStarted || merge._mergeCommandStarted;

            await session.CleanupAfterCancelAsync().ConfigureAwait(false);

            if (!isCancel ||
                !commandStarted ||
                state.Context == null ||
                state.Snapshot == null)
            {
                return;
            }

            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(
                    state.Context.OpDir,
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (pending != 0)
            {
                merge.LogWarning(
                    "[CANCEL LOCAL MERGE] Cleanup left pending changes; " +
                    "snapshot was kept.");
                return;
            }

            // Cleanup reverted the whole local merge. Leaving the
            // snapshot behind would make a later Undo reverse a merge
            // that was never committed.
            merge._snapshotManager.LoadFromFile();

            if (merge._snapshotManager.HasRollbackPoint &&
                UrlsEqual(
                    merge._snapshotManager.LastMergeSource,
                    state.Snapshot.Source) &&
                (string.IsNullOrWhiteSpace(
                     merge._snapshotManager.LastMergeWorkingCopyUrl) ||
                 UrlsEqual(
                     merge._snapshotManager.LastMergeWorkingCopyUrl,
                     state.Snapshot.WorkingCopyUrl)))
            {
                ClearSnapshotAndVerify(merge, operationName);
                merge.LogInfo(
                    "[CANCEL LOCAL MERGE] Cleanup discarded the local merge; " +
                    "snapshot cleared.");
            }
        }

        internal static async Task RevertToHeadAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            if (!IsManagerReady(merge, "Reset to HEAD"))
                return;

            string workingDir = GetWorkingDir(merge);
            bool obstructionsJustDeleted = merge._obstructionsJustDeleted;

            if (!TryConfirmRevertToHead(merge, workingDir))
            {
                merge.LogWarningBlock(
                    "Reset to HEAD",
                    "This will discard ALL local changes in the WC anchor " +
                    "and update to the latest repository revision.\n" +
                    "Press the button again within 5 seconds to confirm.");
                return;
            }

            bool completed = false;

            if (!SvnMergeOperationSession.TryBegin(
                    merge,
                    "[Reset to HEAD] Another operation is already in progress.",
                    out SvnMergeOperationSession session))
            {
                return;
            }

            using (session)
            {
                try
                {
                    completed = await ExecuteRevertToHeadAsync(
                            session,
                            workingDir)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    merge.LogWarning("[RevertToHead] Cancelled by user.");
                    await session.CleanupAfterCancelAsync()
                        .ConfigureAwait(false);
                }
                catch (SvnPathException ex)
                {
                    merge.LogErrorLocal($"[Reset Error][Paths] {ex.Message}");
                }
                catch (Exception ex)
                {
                    merge.LogErrorLocal($"[Reset Error] {ex.Message}");
                }
            }

            RestoreObstructionFlag(
                merge,
                workingDir,
                obstructionsJustDeleted,
                completed);
        }

        private static async Task<bool> ExecuteRevertToHeadAsync(
            SvnMergeOperationSession session,
            string workingDir)
        {
            SVNMerge merge = session.Merge;
            CancellationToken token = session.Token;

            // Rescue operation: auto-anchor, no fallback to WorkingDir.
            string opDir = await SvnMergeContextResolver
                .ResolveOpDirAsync(merge, token)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(opDir) || !Directory.Exists(opDir))
                throw new InvalidOperationException(
                    "Operation directory is unavailable.");

            opDir = opDir.Trim();

            SvnPathSettings paths = await SvnPathSettings
                .LoadForAsync(workingDir, token)
                .ConfigureAwait(false);

            if (paths == null)
                throw new InvalidOperationException(
                    "Path settings are unavailable.");

            SvnWcInfo wc = await SvnWcInfo
                .ReadAsync(opDir, token)
                .ConfigureAwait(false);

            if (wc == null || !wc.IsOperationRoot(paths))
            {
                throw new InvalidOperationException(
                    "Reset aborted: operation directory is not a " +
                    "trunk/branch/tag root ('" +
                    (wc?.RelativeUrl ?? "unknown") + "', " + opDir +
                    "), not an operation root. Nothing was reverted.");
            }

            session.SetOperationDir(opDir);

            string wcRoot = !string.IsNullOrWhiteSpace(wc.WcRootAbsPath)
                ? wc.WcRootAbsPath.Trim()
                : SvnMergeContextResolver.TryFindWcRoot(opDir);

            if (!string.IsNullOrWhiteSpace(wcRoot))
                merge._cachedWcRoot = wcRoot;

            if (!ProjectUnchanged(merge, workingDir, "Reset to HEAD"))
                return false;

            // The anchor intentionally contains changes to discard.
            // Marking them as pre-existing makes cancel cleanup run
            // only svn cleanup instead of repeating the destructive
            // revert after the user pressed Cancel.
            merge._hadLocalChangesBeforeMerge = true;
            merge._mergeCommandStarted = true;

            await SvnMergeCommandRunner.RunCheckedAsync(
                    merge,
                    "revert --depth=infinity --non-interactive .",
                    opDir,
                    token,
                    "Reset to HEAD: Revert")
                .ConfigureAwait(false);

            await SvnMergeCommandRunner.RunCheckedAsync(
                    merge,
                    "cleanup --non-interactive",
                    opDir,
                    token,
                    "Reset to HEAD: Cleanup")
                .ConfigureAwait(false);

            await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                    merge,
                    opDir,
                    token,
                    "Reset to HEAD: Update")
                .ConfigureAwait(false);

            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(opDir, CancellationToken.None)
                .ConfigureAwait(false);

            if (pending != 0)
            {
                merge.LogErrorLocal(
                    pending == int.MaxValue
                        ? "[Reset Error] Revert/update finished, but anchor " +
                          "status could not be read. Snapshot was NOT cleared."
                        : $"[Reset Error] {pending} pending change(s) remain " +
                          "after revert/update. Snapshot was NOT cleared.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (!ProjectUnchanged(merge, workingDir, "Reset to HEAD"))
            {
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            merge._snapshotManager.LoadFromFile();

            if (merge._snapshotManager.HasRollbackPoint &&
                !string.IsNullOrWhiteSpace(
                    merge._snapshotManager.LastMergeWorkingCopyUrl) &&
                !UrlsEqual(
                    merge._snapshotManager.LastMergeWorkingCopyUrl,
                    wc.Url))
            {
                merge.LogWarning(
                    "[Reset] Snapshot belongs to a different branch and " +
                    "was not cleared.");
            }
            else
            {
                ClearSnapshotAndVerify(merge, "Reset to HEAD");
            }

            await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
            merge.LogSuccess(
                "[Reset Complete] Working copy anchor is now at HEAD.");
            return true;
        }

        private static bool TryConfirmRevertToHead(
            SVNMerge merge,
            string workingDir)
        {
            string key = (workingDir ?? string.Empty).Trim();

            lock (RevertConfirmLock)
            {
                DateTime now = DateTime.UtcNow;
                double ageSeconds = (now - _pendingRevertUtc).TotalSeconds;

                bool confirmed =
                    ReferenceEquals(_pendingRevertMerge, merge) &&
                    string.Equals(
                        _pendingRevertKey,
                        key,
                        StringComparison.Ordinal) &&
                    ageSeconds >= 0 &&
                    ageSeconds <= 5;

                if (confirmed)
                {
                    _pendingRevertMerge = null;
                    _pendingRevertKey = null;
                    _pendingRevertUtc = DateTime.MinValue;
                    merge._lastRevertToHeadClickTime = -10f;
                    return true;
                }

                _pendingRevertMerge = merge;
                _pendingRevertKey = key;
                _pendingRevertUtc = now;
                return false;
            }
        }

        private static async Task<bool> RefreshContextAfterAncestryAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            SvnMergeContext ctx,
            SnapshotInfo snapshot,
            string operationName,
            CancellationToken token)
        {
            string ancestrySourceRepoPath = NormalizeRepoPath(
                ctx.SourceRepoPath ?? string.Empty);

            if (!string.IsNullOrWhiteSpace(ancestrySourceRepoPath) &&
                !string.Equals(
                    ancestrySourceRepoPath,
                    snapshot.SourceRepoPath,
                    StringComparison.Ordinal))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Ancestry resolved a different source " +
                    $"('{ancestrySourceRepoPath}') than the snapshot " +
                    $"('{snapshot.SourceRepoPath}'); aborting.");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(ctx.SourceUrl))
            {
                string canonicalRepoPath = SvnMergeContextResolver
                    .RepoPathFromUrl(ctx.SourceUrl, ctx.RepoRoot);

                if (string.Equals(
                        NormalizeRepoPath(canonicalRepoPath ?? string.Empty),
                        snapshot.SourceRepoPath,
                        StringComparison.Ordinal))
                {
                    snapshot.Source = ctx.SourceUrl.Trim().TrimEnd('/');
                    snapshot.Command = BuildReverseCommand(snapshot);
                }
            }

            if (string.IsNullOrWhiteSpace(ctx.OpDir) ||
                !Directory.Exists(ctx.OpDir))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Operation directory became unavailable.");
                return false;
            }

            if (!string.Equals(
                    session.OperationDir,
                    ctx.OpDir.Trim(),
                    StringComparison.Ordinal))
            {
                session.SetOperationDir(ctx.OpDir);

                SvnWcInfo wc = await SvnWcInfo
                    .ReadAsync(ctx.OpDir, token)
                    .ConfigureAwait(false);

                ctx.Wc = wc;
                ctx.CurrentUrl = wc.Url?.Trim().TrimEnd('/');
                ctx.RepoRoot = wc.RepoRoot?.Trim().TrimEnd('/');
                session.SetContext(ctx);
                SetCachedWcRootFromAnchor(merge, ctx);

                if (!string.IsNullOrWhiteSpace(snapshot.WorkingCopyUrl) &&
                    !UrlsEqual(ctx.CurrentUrl, snapshot.WorkingCopyUrl))
                {
                    merge.LogErrorLocal(
                        $"[{operationName}] Ancestry auto-anchor changed " +
                        "the branch; aborting.");
                    return false;
                }
            }

            return ValidateContext(merge, ctx, operationName);
        }

        private static bool ValidateContext(
            SVNMerge merge,
            SvnMergeContext ctx,
            string operationName)
        {
            if (ctx == null ||
                ctx.Paths == null ||
                ctx.Wc == null ||
                string.IsNullOrWhiteSpace(ctx.OpDir) ||
                !Directory.Exists(ctx.OpDir) ||
                string.IsNullOrWhiteSpace(ctx.CurrentUrl) ||
                string.IsNullOrWhiteSpace(ctx.RepoRoot))
            {
                merge.LogErrorLocal(
                    $"[{operationName}] Merge context is incomplete; aborting.");
                return false;
            }

            return true;
        }

        private static void SetCachedWcRootFromAnchor(
            SVNMerge merge,
            SvnMergeContext ctx)
        {
            string wcRoot = !string.IsNullOrWhiteSpace(ctx.Wc?.WcRootAbsPath)
                ? ctx.Wc.WcRootAbsPath.Trim()
                : SvnMergeContextResolver.TryFindWcRoot(ctx.OpDir);

            if (!string.IsNullOrWhiteSpace(wcRoot))
                merge._cachedWcRoot = wcRoot;
        }

        private static bool IsManagerReady(SVNMerge merge, string operationName)
        {
            if (merge != null && merge.IsReady())
                return true;

            merge?.LogErrorLocal(
                $"[{operationName}] SVN Manager / WorkingDir is not initialized.");
            return false;
        }

        private static string GetWorkingDir(SVNMerge merge)
        {
            return (merge.SVNManager?.WorkingDir ?? string.Empty).Trim();
        }

        private static bool ProjectUnchanged(
            SVNMerge merge,
            string workingDir,
            string operationName)
        {
            string current = GetWorkingDir(merge);

            if (string.Equals(
                    current,
                    (workingDir ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            merge.LogWarning(
                $"[{operationName}] Project changed during the operation; " +
                "aborting before modifying the new project.");
            return false;
        }

        private static void RestoreObstructionFlag(
            SVNMerge merge,
            string workingDir,
            bool obstructionsJustDeleted,
            bool completed)
        {
            if (completed || !obstructionsJustDeleted)
                return;

            if (!string.Equals(
                    GetWorkingDir(merge),
                    (workingDir ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            merge._obstructionsJustDeleted = true;
        }

        private static void ClearSnapshotAndVerify(
            SVNMerge merge,
            string operationName)
        {
            try
            {
                merge._snapshotManager.ClearRollbackSnapshot();
                merge._snapshotManager.LoadFromFile();

                if (merge._snapshotManager.HasRollbackPoint)
                {
                    merge.LogWarning(
                        $"[{operationName}] Operation completed, but the " +
                        "snapshot file could not be removed and was loaded " +
                        "again. Delete it manually before another Undo/Cancel.");
                }
            }
            catch (Exception ex)
            {
                merge.LogWarning(
                    $"[{operationName}] Could not verify snapshot cleanup: " +
                    ex.Message);
            }
        }

        private static async Task RefreshAfterOperationAsync(SVNMerge merge)
        {
            try
            {
                // RefreshResolveUI already refreshes status.
                await merge.RefreshResolveUI().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                merge.LogWarning($"[Refresh] {ex.Message}");
            }
        }


        private static bool UrlsEqual(string left, string right)
        {
            return string.Equals(
                SVNMerge.Normalize(left),
                SVNMerge.Normalize(right),
                StringComparison.Ordinal);
        }
    }
}
