using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Forward merges: normal merge, force sync and cherry-pick.
    /// Common order: resolve context -> pending check -> ancestry ->
    /// update -> pending re-check -> eligibility/validation ->
    /// snapshot -> merge command.
    ///
    /// Snapshot rule: the previous rollback point is NOT cleared
    /// before capture. Capture overwrites it only after the new
    /// snapshot is validated and saved; a failed capture leaves the
    /// old Undo point intact. If the merge then fails or is cancelled
    /// and cleanup leaves no pending changes, the previous snapshot
    /// is restored instead of leaving no rollback point at all.
    /// </summary>
    internal static class SvnMergeExecutor
    {
        private sealed class PreviousSnapshot
        {
            public string SourceUrl;
            public string RevisionBefore;
            public string RevisionAfter;
            public string RevisionList;
            public string WorkingCopyUrl;
        }

        private sealed class DryRunTracker
        {
            private readonly bool _isDryRun;
            private bool _raised;

            public DryRunTracker(bool isDryRun)
            {
                _isDryRun = isDryRun;
            }

            public void MarkRaisedByProcessResult()
            {
                if (_isDryRun)
                    _raised = true;
            }

            public void RaiseOnceIfNeeded(SVNMerge merge)
            {
                if (!_isDryRun || _raised || merge == null)
                    return;

                _raised = true;

                try
                {
                    merge.RaiseDryRunCompleted(new SVNMerge.MergeFileResult());
                }
                catch (Exception ex)
                {
                    try
                    {
                        merge.LogWarning(
                            "[Dry Run] Could not notify completion: " + ex.Message);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static readonly object ForceConfirmLock = new object();
        private static SVNMerge _pendingForceMerge;
        private static string _pendingForceKey;
        private static DateTime _pendingForceUtc = DateTime.MinValue;

        internal static async Task ExecuteMergeAsync(
            SVNMerge merge,
            string sourceInput,
            bool isDryRun)
        {
            var dryRun = new DryRunTracker(isDryRun);

            try
            {
                if (merge == null)
                    return;

                if (merge.SVNManager == null || merge.SVNUI == null)
                {
                    merge.LogErrorLocal("[Error] SVN Manager or UI not initialized.");
                    return;
                }

                if (!SvnMergeOperationSession.TryBegin(
                        merge,
                        "[Merge] Another operation is already in progress.",
                        out SvnMergeOperationSession session))
                {
                    return;
                }

                using (session)
                {
                    CancellationToken token = session.Token;
                    SvnMergeContext ctx = null;
                    PreviousSnapshot previous = null;

                    try
                    {
                        ctx = await PrepareContextAsync(merge, session, token)
                            .ConfigureAwait(false);

                        if (!ValidateContext(merge, ctx, "Merge"))
                            return;

                        string sourceRepoPath = await SvnMergeContextResolver
                            .ResolveSourceRepoPathAsync(merge, ctx, sourceInput, token)
                            .ConfigureAwait(false);

                        string sourceUrl = SvnLayoutResolver.BuildUrl(
                            ctx.RepoRoot, sourceRepoPath);

                        merge.LogInfoBlock(
                            "MERGE SESSION START",
                            $"Source: {sourceUrl}\n" +
                            $"Target: {ctx.CurrentUrl}\n" +
                            $"Anchor: {ctx.OpDir}\n" +
                            $"Mode  : {(isDryRun ? "DRY RUN" : "LIVE MERGE")}");

                        if (!await CheckSourceAsync(merge, ctx, sourceUrl, "Merge", token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        if (!await CheckPendingAsync(
                                    merge, ctx, "MERGE BLOCKED",
                                    "Working copy anchor contains uncommitted changes.\n" +
                                    "Commit, revert or cleanup before merging again.",
                                    token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        if (!await SvnMergeGuard.EnsureAncestryAsync(
                                merge, ctx, sourceRepoPath, "Merge", token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        sourceUrl = await RefreshSourceAfterAncestryAsync(
                                merge, session, ctx, sourceUrl, "Merge", token)
                            .ConfigureAwait(false);

                        if (sourceUrl == null)
                            return;

                        await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                            merge, ctx.OpDir, token, "Updating Working Copy")
                            .ConfigureAwait(false);

                        if (!await CheckPendingAfterUpdateAsync(merge, ctx, token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        bool sourceIsTrunk =
                            SVNMerge.Normalize(sourceUrl) ==
                            SVNMerge.Normalize(ctx.TrunkUrl);

                        bool currentIsTrunk =
                            SVNMerge.Normalize(ctx.CurrentUrl) ==
                            SVNMerge.Normalize(ctx.TrunkUrl);

                        SvnMergeEligibilityResult eligibility =
                            await SvnMergeEligibility.CheckAsync(
                                merge,
                                ctx,
                                sourceUrl,
                                sourceIsTrunk,
                                currentIsTrunk,
                                token).ConfigureAwait(false);

                        if (eligibility == null || !eligibility.Allowed)
                            return;

                        if (!isDryRun &&
                            !TryCaptureSnapshot(
                                merge, session, ctx, sourceUrl, eligibility,
                                out previous))
                        {
                            return;
                        }

                        string output = await ExecuteMergeCommandAsync(
                                merge,
                                sourceUrl,
                                isDryRun,
                                ctx.OpDir,
                                token)
                            .ConfigureAwait(false);

                        bool hadSvnError =
                            SvnMergeCommandRunner.IsSvnErrorOutput(output);

                        // The command has finished. A cancel pressed now
                        // must not turn into a cleanup-revert of a
                        // completed merge, so result processing and the
                        // refresh below ignore the session token.
                        SvnMergeCommandRunner.ProcessMergeResult(
                            merge, output, isDryRun, CancellationToken.None);
                        dryRun.MarkRaisedByProcessResult();

                        if (!isDryRun)
                        {
                            if (hadSvnError)
                            {
                                await RestorePreviousIfNoPendingAsync(
                                        merge, session, previous, ctx)
                                    .ConfigureAwait(false);
                            }

                            await RefreshAfterMergeAsync(merge)
                                .ConfigureAwait(false);

                            if (token.IsCancellationRequested)
                            {
                                merge.LogWarning(
                                    "[Merge] Cancel arrived after the merge command " +
                                    "finished; the merge result was kept.");
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        await HandleCancelAsync(merge, session, previous, ctx, "Merge")
                            .ConfigureAwait(false);
                    }
                    catch (SvnPathException ex)
                    {
                        merge.LogErrorLocal($"[Merge][Paths] {ex.Message}");
                        merge.LogWarning(
                            "Configure paths in Settings > Path Settings " +
                            "(Detect / WC anchor / Source).");
                        RestorePreviousIfCommandNotStarted(merge, session, previous);
                    }
                    catch (Exception ex)
                    {
                        merge.LogErrorLocal($"[Merge Error] {ex.Message}");
                        RestorePreviousIfCommandNotStarted(merge, session, previous);
                    }
                }
            }
            finally
            {
                // Every dry-run exit path notifies the UI exactly once:
                // blocked, failed, cancelled and completed alike.
                dryRun.RaiseOnceIfNeeded(merge);
            }
        }

        internal static async Task ForceMergeFromTrunkAsync(
            SVNMerge merge,
            string sourceInput)
        {
            if (merge == null)
                return;

            if (merge.SVNManager == null || merge.SVNUI == null)
            {
                merge.LogErrorLocal("[Force Sync] SVN Manager or UI not initialized.");
                return;
            }

            if (!TryConfirmForceSync(merge, sourceInput))
            {
                string sourceDisplay = string.IsNullOrWhiteSpace(sourceInput)
                    ? "the configured trunk"
                    : "'" + sourceInput.Trim() + "'";

                merge.LogWarningBlock(
                    "FORCE SYNC",
                    $"This operation pulls ALL pending revisions from {sourceDisplay}.\n" +
                    "Working copy anchor must be clean.\n" +
                    "Ancestry is NOT ignored — mergeinfo remains consistent.\n" +
                    "Press the button again within 5 seconds to confirm.");
                return;
            }

            if (!SvnMergeOperationSession.TryBegin(
                    merge,
                    "[Force Sync] Another operation is already in progress.",
                    out SvnMergeOperationSession session))
            {
                return;
            }

            using (session)
            {
                CancellationToken token = session.Token;
                SvnMergeContext ctx = null;
                PreviousSnapshot previous = null;

                try
                {
                    ctx = await PrepareContextAsync(merge, session, token)
                        .ConfigureAwait(false);

                    if (!ValidateContext(merge, ctx, "Force Sync"))
                        return;

                    string sourceRepoPath;

                    if (string.IsNullOrWhiteSpace(sourceInput))
                    {
                        sourceRepoPath = ctx.Paths.TrunkRepoPath;

                        if (string.IsNullOrWhiteSpace(sourceRepoPath))
                        {
                            throw new SvnPathException(
                                "Trunk repo path is empty in Path Settings.");
                        }
                    }
                    else
                    {
                        sourceRepoPath = await SvnMergeContextResolver
                            .ResolveSourceRepoPathAsync(merge, ctx, sourceInput, token)
                            .ConfigureAwait(false);
                    }

                    string sourceUrl = SvnLayoutResolver.BuildUrl(
                        ctx.RepoRoot, sourceRepoPath);

                    merge.LogInfoBlock(
                        "FORCE SYNC",
                        $"Source: {sourceUrl}\n" +
                        $"Target: {ctx.CurrentUrl}\n" +
                        $"Anchor: {ctx.OpDir}\n" +
                        "Ancestry check: ENFORCED (no --ignore-ancestry).");

                    if (!await CheckSourceAsync(
                                merge, ctx, sourceUrl, "Force Sync", token)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    if (!await CheckPendingAsync(
                                merge, ctx, "FORCE SYNC BLOCKED",
                                "Working copy anchor contains uncommitted changes.\n" +
                                "Commit, revert or cleanup before force sync.",
                                token)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    if (!await SvnMergeGuard.EnsureAncestryAsync(
                            merge, ctx, sourceRepoPath, "Force Sync", token)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    sourceUrl = await RefreshSourceAfterAncestryAsync(
                            merge, session, ctx, sourceUrl, "Force Sync", token)
                        .ConfigureAwait(false);

                    if (sourceUrl == null)
                        return;

                    await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                        merge, ctx.OpDir, token, "Force Sync Update")
                        .ConfigureAwait(false);

                    if (!await CheckPendingAfterUpdateAsync(merge, ctx, token)
                            .ConfigureAwait(false))
                    {
                        return;
                    }

                    bool sourceIsTrunk =
                        SVNMerge.Normalize(sourceUrl) ==
                        SVNMerge.Normalize(ctx.TrunkUrl);

                    bool currentIsTrunk =
                        SVNMerge.Normalize(ctx.CurrentUrl) ==
                        SVNMerge.Normalize(ctx.TrunkUrl);

                    SvnMergeEligibilityResult eligibility =
                        await SvnMergeEligibility.CheckAsync(
                            merge,
                            ctx,
                            sourceUrl,
                            sourceIsTrunk,
                            currentIsTrunk,
                            token).ConfigureAwait(false);

                    if (eligibility == null || !eligibility.Allowed)
                        return;

                    if (!TryCaptureSnapshot(
                            merge, session, ctx, sourceUrl, eligibility,
                            out previous, out SvnMergeSnapshotCaptureResult capture))
                    {
                        return;
                    }

                    string args;

                    if (capture.RollbackAvailable && capture.Revisions.Count > 0)
                    {
                        args = SvnMergeCommandRunner.BuildCherryPickCommand(
                            sourceUrl,
                            capture.Revisions);

                        merge.LogInfo(
                            "[Force Sync] Revisions: " +
                            SvnMergeRevisionParser.FormatRevisionSummary(
                                capture.Revisions));
                    }
                    else
                    {
                        args =
                            $"merge {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                            "--non-interactive --accept postpone";
                    }

                    merge._mergeCommandStarted = true;

                    string output = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                        merge, args, ctx.OpDir, true, token, "Force Sync")
                        .ConfigureAwait(false);

                    bool hadSvnError =
                        SvnMergeCommandRunner.IsSvnErrorOutput(output);

                    SvnMergeCommandRunner.ProcessMergeResult(
                        merge, output, false, CancellationToken.None);

                    if (hadSvnError)
                    {
                        await RestorePreviousIfNoPendingAsync(
                                merge, session, previous, ctx)
                            .ConfigureAwait(false);
                    }

                    await RefreshAfterMergeAsync(merge).ConfigureAwait(false);

                    if (token.IsCancellationRequested)
                    {
                        merge.LogWarning(
                            "[Force Sync] Cancel arrived after the merge command " +
                            "finished; the merge result was kept.");
                    }
                    else if (!hadSvnError && !HasConflictMarkers(output))
                    {
                        merge.LogWarning(
                            "Please commit this merge immediately to record the history.");
                    }
                }
                catch (OperationCanceledException)
                {
                    await HandleCancelAsync(
                            merge, session, previous, ctx, "Force Sync")
                        .ConfigureAwait(false);
                }
                catch (SvnPathException ex)
                {
                    merge.LogErrorLocal($"[Force Sync][Paths] {ex.Message}");
                    RestorePreviousIfCommandNotStarted(merge, session, previous);
                }
                catch (Exception ex)
                {
                    merge.LogErrorLocal($"[Force Sync Error] {ex.Message}");
                    RestorePreviousIfCommandNotStarted(merge, session, previous);
                }
            }
        }

        internal static async Task CherryPickMergeAsync(
            SVNMerge merge,
            string sourceInput,
            string revisionInput,
            bool isDryRun)
        {
            var dryRun = new DryRunTracker(isDryRun);

            try
            {
                if (merge == null)
                    return;

                if (merge.SVNManager == null || merge.SVNUI == null)
                {
                    merge.LogErrorLocal("[Error] SVN Manager or UI not initialized.");
                    return;
                }

                if (!SvnMergeOperationSession.TryBegin(
                        merge,
                        "[Cherry-pick] Another operation is already in progress.",
                        out SvnMergeOperationSession session))
                {
                    return;
                }

                using (session)
                {
                    CancellationToken token = session.Token;
                    SvnMergeContext ctx = null;
                    PreviousSnapshot previous = null;

                    try
                    {
                        if (string.IsNullOrWhiteSpace(revisionInput))
                        {
                            merge.LogErrorLocal("[Cherry-pick] No revision specified.");
                            return;
                        }

                        var revisionItems =
                            SvnRevisionRangeParser.Parse(revisionInput);

                        if (revisionItems == null || revisionItems.Count == 0)
                        {
                            merge.LogErrorLocal(
                                "[Cherry-pick] No valid revisions specified.");
                            return;
                        }

                        if (!SvnMergeRevisionParser.TryExpandRevisionItems(
                                revisionItems,
                                out List<long> expanded,
                                out string expandError))
                        {
                            merge.LogErrorLocal($"[Cherry-pick] {expandError}");
                            return;
                        }

                        // Snapshot range and merge command both assume a
                        // sorted unique list; do not trust the parser.
                        List<long> revisions = expanded
                            .Where(revision => revision > 0)
                            .Distinct()
                            .OrderBy(revision => revision)
                            .ToList();

                        if (revisions.Count == 0)
                        {
                            merge.LogErrorLocal(
                                "[Cherry-pick] No valid revisions specified.");
                            return;
                        }

                        if (revisions.Count > SvnMergeLimits.MaxUndoListRevisions)
                        {
                            merge.LogErrorLocal(
                                $"[Cherry-pick] Too many revisions: {revisions.Count}. " +
                                $"Limit is {SvnMergeLimits.MaxUndoListRevisions}.");
                            return;
                        }

                        ctx = await PrepareContextAsync(merge, session, token)
                            .ConfigureAwait(false);

                        if (!ValidateContext(merge, ctx, "Cherry-pick"))
                            return;

                        string sourceRepoPath = await SvnMergeContextResolver
                            .ResolveSourceRepoPathAsync(merge, ctx, sourceInput, token)
                            .ConfigureAwait(false);

                        string sourceUrl = SvnLayoutResolver.BuildUrl(
                            ctx.RepoRoot, sourceRepoPath);

                        merge.LogInfoBlock(
                            "CHERRY-PICK SESSION START",
                            $"Source: {sourceUrl}\n" +
                            $"Target: {ctx.CurrentUrl}\n" +
                            $"Anchor: {ctx.OpDir}\n" +
                            $"Revisions: {SvnMergeRevisionParser.FormatRevisionSummary(revisions)}\n" +
                            $"Mode: {(isDryRun ? "DRY RUN" : "LIVE")}");

                        if (!await CheckSourceAsync(
                                    merge, ctx, sourceUrl, "Cherry-pick", token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        if (!await CheckPendingAsync(
                                    merge, ctx, "MERGE BLOCKED",
                                    "Working copy anchor contains uncommitted changes.\n" +
                                    "Commit, revert or cleanup before cherry-picking.",
                                    token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        if (!await SvnMergeGuard.EnsureAncestryAsync(
                                merge, ctx, sourceRepoPath, "Cherry-pick", token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        sourceUrl = await RefreshSourceAfterAncestryAsync(
                                merge, session, ctx, sourceUrl, "Cherry-pick", token)
                            .ConfigureAwait(false);

                        if (sourceUrl == null)
                            return;

                        await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                            merge, ctx.OpDir, token, "Cherry-Pick Update")
                            .ConfigureAwait(false);

                        if (!await CheckPendingAfterUpdateAsync(merge, ctx, token)
                                .ConfigureAwait(false))
                        {
                            return;
                        }

                        SvnCherryPickValidationResult validation =
                            await SvnMergeEligibility.ValidateCherryPickAsync(
                                merge,
                                ctx,
                                sourceUrl,
                                revisions,
                                token).ConfigureAwait(false);

                        if (validation == null || !validation.Valid)
                            return;

                        int previewFiles = validation.Preview?.Files?.Count ?? 0;

                        merge.LogInfoBlock(
                            "REVISION CONTENTS",
                            $"Commit msg: {validation.CommitMessage}\n" +
                            $"Files affected: {previewFiles}");

                        // Build the command before touching the snapshot:
                        // a build failure must not overwrite the old
                        // rollback point.
                        string args = SvnMergeCommandRunner.BuildCherryPickCommand(
                            sourceUrl,
                            revisions,
                            isDryRun);

                        if (!isDryRun)
                        {
                            previous = ReadPreviousSnapshot(merge);

                            long firstPeg = Math.Max(0, revisions[0] - 1);

                            try
                            {
                                merge._snapshotManager.SetSnapshot(
                                    sourceUrl,
                                    firstPeg.ToString(),
                                    revisions[revisions.Count - 1].ToString(),
                                    string.Join(",", revisions),
                                    ctx.CurrentUrl);
                            }
                            catch (Exception ex)
                            {
                                merge.LogErrorLocal(
                                    "[Cherry-pick] Invalid rollback snapshot: " +
                                    ex.Message);
                                return;
                            }

                            if (!merge._snapshotManager.SaveRollbackSnapshot())
                            {
                                // Save failure reverts memory to the
                                // persisted snapshot and restores the
                                // file; the previous Undo point is still
                                // there. Do not clear it.
                                merge.LogErrorLocal(
                                    "[Cherry-pick] Failed to save rollback snapshot. " +
                                    "Cherry-pick aborted before changing the working copy.");
                                return;
                            }

                            session.SnapshotSessionStarted = true;

                            merge.LogInfoBlock(
                                "CHERRY-PICK SNAPSHOT",
                                "Created rollback point for " +
                                SvnMergeRevisionParser.FormatRevisionSummary(revisions) +
                                ".");
                        }

                        if (!isDryRun)
                            merge._mergeCommandStarted = true;

                        string output;

                        try
                        {
                            output = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                                    merge,
                                    args,
                                    ctx.OpDir,
                                    !isDryRun,
                                    token,
                                    "Cherry-Pick Merge")
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                            when (SvnMergeCommandRunner.IsAncestryError(ex))
                        {
                            SvnMergeGuard.LogAncestryFailure(merge, "Cherry-pick", ex);
                            throw;
                        }

                        bool hadSvnError =
                            SvnMergeCommandRunner.IsSvnErrorOutput(output);

                        SvnMergeCommandRunner.ProcessMergeResult(
                            merge, output, isDryRun, CancellationToken.None);
                        dryRun.MarkRaisedByProcessResult();

                        if (!isDryRun)
                        {
                            if (hadSvnError)
                            {
                                await RestorePreviousIfNoPendingAsync(
                                        merge, session, previous, ctx)
                                    .ConfigureAwait(false);
                            }

                            await RefreshAfterMergeAsync(merge)
                                .ConfigureAwait(false);

                            if (token.IsCancellationRequested)
                            {
                                merge.LogWarning(
                                    "[Cherry-pick] Cancel arrived after the merge " +
                                    "command finished; the merge result was kept.");
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        await HandleCancelAsync(
                                merge, session, previous, ctx, "Cherry-pick")
                            .ConfigureAwait(false);
                    }
                    catch (SvnPathException ex)
                    {
                        merge.LogErrorLocal($"[Cherry-pick][Paths] {ex.Message}");
                        RestorePreviousIfCommandNotStarted(merge, session, previous);
                    }
                    catch (Exception ex)
                    {
                        merge.LogErrorLocal($"[Cherry-pick Error] {ex.Message}");
                        RestorePreviousIfCommandNotStarted(merge, session, previous);
                    }
                }
            }
            finally
            {
                dryRun.RaiseOnceIfNeeded(merge);
            }
        }

        private static async Task<string> ExecuteMergeCommandAsync(
            SVNMerge merge,
            string sourceUrl,
            bool isDryRun,
            string opDir,
            CancellationToken token)
        {
            string dryRunFlag = isDryRun ? "--dry-run " : string.Empty;

            string args =
                $"merge {dryRunFlag}" +
                $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                "--non-interactive --accept postpone";

            if (!isDryRun)
                merge._mergeCommandStarted = true;

            try
            {
                return await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                        merge,
                        args,
                        opDir,
                        !isDryRun,
                        token,
                        isDryRun ? "Dry-Run Merge" : "Live Merge")
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (SvnMergeCommandRunner.IsAncestryError(ex))
            {
                SvnMergeGuard.LogAncestryFailure(merge, "Merge", ex);
                throw;
            }
        }

        private static async Task<SvnMergeContext> PrepareContextAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            CancellationToken token)
        {
            SvnMergeContext ctx = await SvnMergeContextResolver
                .ResolveAsync(merge, token).ConfigureAwait(false);

            session.SetContext(ctx);

            if (ctx != null && !string.IsNullOrWhiteSpace(ctx.OpDir))
            {
                // Snapshot path must resolve inside the anchor's WC,
                // not from a container WorkingDir that may contain
                // several working copies.
                string wcRoot =
                    SvnMergeContextResolver.TryFindWcRoot(ctx.OpDir);

                if (!string.IsNullOrWhiteSpace(wcRoot))
                    merge._cachedWcRoot = wcRoot.Trim();
            }

            await merge.EnsureWcRootAsync(token).ConfigureAwait(false);
            return ctx;
        }

        private static bool ValidateContext(
            SVNMerge merge,
            SvnMergeContext ctx,
            string tag)
        {
            if (ctx != null &&
                ctx.Paths != null &&
                !string.IsNullOrWhiteSpace(ctx.OpDir) &&
                !string.IsNullOrWhiteSpace(ctx.RepoRoot) &&
                !string.IsNullOrWhiteSpace(ctx.CurrentUrl) &&
                !string.IsNullOrWhiteSpace(ctx.TrunkUrl))
            {
                return true;
            }

            merge.LogErrorLocal(
                $"[{tag}] Merge context is incomplete. Aborted before any change.");
            return false;
        }

        private static async Task<bool> CheckSourceAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceUrl,
            string tag,
            CancellationToken token)
        {
            if (SVNMerge.Normalize(sourceUrl) ==
                SVNMerge.Normalize(ctx.CurrentUrl))
            {
                merge.LogErrorLocal(
                    tag == "Cherry-pick"
                        ? "Cannot cherry-pick from the same branch into itself."
                        : "Cannot merge branch into itself.");
                return false;
            }

            if (!await SvnMergeContextResolver
                    .RepositoriesMatchAsync(ctx, sourceUrl, token)
                    .ConfigureAwait(false))
            {
                merge.LogErrorLocal(
                    $"[{tag}] Repository UUID mismatch or unavailable.");
                return false;
            }

            return true;
        }

        private static async Task<string> RefreshSourceAfterAncestryAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            SvnMergeContext ctx,
            string sourceUrl,
            string tag,
            CancellationToken token)
        {
            // Ancestry may resolve a different anchor directory. The
            // session must clean up the anchor actually used, not the
            // one resolved before the ancestry check.
            session.SetOperationDir(ctx.OpDir);

            string ancestrySourceUrl = ctx.SourceUrl?.Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(ancestrySourceUrl) ||
                SVNMerge.Normalize(ancestrySourceUrl) ==
                SVNMerge.Normalize(sourceUrl))
            {
                return sourceUrl;
            }

            merge.LogWarning(
                $"[{tag}] Ancestry resolved source to {ancestrySourceUrl} " +
                $"(was {sourceUrl}); re-validating.");

            return await CheckSourceAsync(
                        merge, ctx, ancestrySourceUrl, tag, token)
                    .ConfigureAwait(false)
                ? ancestrySourceUrl
                : null;
        }

        private static async Task<bool> CheckPendingAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string blockedTitle,
            string blockedBody,
            CancellationToken token)
        {
            bool pending = await SvnMergeGuard
                .HasPendingChangesAsync(merge, ctx.OpDir, token)
                .ConfigureAwait(false);

            merge._hadLocalChangesBeforeMerge = pending;

            if (!pending)
                return true;

            merge.LogWarningBlock(blockedTitle, blockedBody);
            return false;
        }

        private static async Task<bool> CheckPendingAfterUpdateAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            CancellationToken token)
        {
            // Update must not leave local changes behind (mergeinfo,
            // obstructed paths). Eligibility and the snapshot are only
            // meaningful on a clean, fully updated anchor.
            return await CheckPendingAsync(
                    merge, ctx, "MERGE BLOCKED",
                    "svn update left pending changes in the anchor.\n" +
                    "Commit, revert or cleanup before merging.",
                    token)
                .ConfigureAwait(false);
        }

        private static bool TryCaptureSnapshot(
            SVNMerge merge,
            SvnMergeOperationSession session,
            SvnMergeContext ctx,
            string sourceUrl,
            SvnMergeEligibilityResult eligibility,
            out PreviousSnapshot previous)
        {
            return TryCaptureSnapshot(
                merge, session, ctx, sourceUrl, eligibility,
                out previous, out _);
        }

        private static bool TryCaptureSnapshot(
            SVNMerge merge,
            SvnMergeOperationSession session,
            SvnMergeContext ctx,
            string sourceUrl,
            SvnMergeEligibilityResult eligibility,
            out PreviousSnapshot previous,
            out SvnMergeSnapshotCaptureResult capture)
        {
            previous = ReadPreviousSnapshot(merge);

            capture = SvnMergeEligibility.CaptureSnapshot(
                merge,
                sourceUrl,
                ctx.CurrentUrl,
                eligibility);

            if (capture == null || !capture.Success)
            {
                // Old snapshot was never cleared and a failed save
                // restores it; the previous Undo point survives.
                return false;
            }

            session.SnapshotSessionStarted = true;

            if (!capture.RollbackAvailable)
            {
                // Merge proceeds without Undo (> limit). The previous
                // rollback point would be stale after this merge, so
                // it is cleared now, after capture succeeded. It is
                // still restored if the merge fails/cancels cleanly.
                merge._snapshotManager.ClearRollbackSnapshot();
                merge.LogWarning(
                    "[Snapshot] Previous rollback point cleared: this merge " +
                    "has no Undo snapshot.");
            }

            return true;
        }

        private static PreviousSnapshot ReadPreviousSnapshot(SVNMerge merge)
        {
            try
            {
                merge._snapshotManager.LoadFromFile();

                if (!merge._snapshotManager.HasRollbackPoint)
                    return null;

                var previous = new PreviousSnapshot
                {
                    SourceUrl = merge._snapshotManager.LastMergeSource,
                    RevisionBefore = merge._snapshotManager.LastMergeRevisionBefore,
                    RevisionAfter = merge._snapshotManager.LastMergeRevisionAfter,
                    RevisionList = merge._snapshotManager.LastMergeRevisionList,
                    WorkingCopyUrl = merge._snapshotManager.LastMergeWorkingCopyUrl
                };

                if (string.IsNullOrWhiteSpace(previous.SourceUrl) ||
                    string.IsNullOrWhiteSpace(previous.RevisionBefore) ||
                    string.IsNullOrWhiteSpace(previous.RevisionAfter))
                {
                    return null;
                }

                return previous;
            }
            catch (Exception ex)
            {
                merge.LogWarning(
                    "[Snapshot] Could not read previous rollback point: " +
                    ex.Message);
                return null;
            }
        }

        private static async Task HandleCancelAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            PreviousSnapshot previous,
            SvnMergeContext ctx,
            string tag)
        {
            merge.LogWarning($"[{tag}] Cancelled by user.");

            await session.CleanupAfterCancelAsync().ConfigureAwait(false);

            if (!session.SnapshotSessionStarted)
                return;

            if (ctx == null)
            {
                RestorePreviousSnapshot(merge, session, previous);
                return;
            }

            // Restore the old Undo point only when cleanup really left
            // a clean anchor. Partial merge changes keep the new
            // snapshot so Undo/Cancel can still use it.
            await RestorePreviousIfNoPendingAsync(merge, session, previous, ctx)
                .ConfigureAwait(false);
        }

        private static async Task RestorePreviousIfNoPendingAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            PreviousSnapshot previous,
            SvnMergeContext ctx)
        {
            if (!session.SnapshotSessionStarted)
                return;

            bool pending = await SvnMergeGuard
                .HasPendingChangesAsync(ctx.OpDir, CancellationToken.None)
                .ConfigureAwait(false);

            if (pending)
            {
                merge.LogWarning(
                    "[Snapshot] Pending changes remain; keeping the new " +
                    "rollback snapshot.");
                session.SnapshotSessionStarted = false;
                return;
            }

            RestorePreviousSnapshot(merge, session, previous);
        }

        private static void RestorePreviousIfCommandNotStarted(
            SVNMerge merge,
            SvnMergeOperationSession session,
            PreviousSnapshot previous)
        {
            if (!session.SnapshotSessionStarted)
                return;

            if (merge._mergeCommandStarted)
            {
                merge.LogWarning(
                    "[Snapshot] Merge command had started; keeping the new " +
                    "rollback snapshot.");
                session.SnapshotSessionStarted = false;
                return;
            }

            RestorePreviousSnapshot(merge, session, previous);
        }

        private static void RestorePreviousSnapshot(
            SVNMerge merge,
            SvnMergeOperationSession session,
            PreviousSnapshot previous)
        {
            session.SnapshotSessionStarted = false;

            try
            {
                if (previous == null)
                {
                    merge._snapshotManager.ClearRollbackSnapshot();
                    return;
                }

                merge._snapshotManager.SetSnapshot(
                    previous.SourceUrl,
                    previous.RevisionBefore,
                    previous.RevisionAfter,
                    previous.RevisionList,
                    previous.WorkingCopyUrl);

                if (merge._snapshotManager.SaveRollbackSnapshot())
                {
                    merge.LogInfo(
                        "[Snapshot] Previous rollback point restored.");
                }
                else
                {
                    merge.LogWarning(
                        "[Snapshot] Could not restore the previous rollback " +
                        "point; keeping the current snapshot state.");
                }
            }
            catch (Exception ex)
            {
                merge.LogWarning(
                    "[Snapshot] Could not restore the previous rollback " +
                    "point: " + ex.Message);
            }
        }

        private static async Task RefreshAfterMergeAsync(SVNMerge merge)
        {
            try
            {
                // RefreshResolveUI already refreshes status; calling
                // SVNManager.RefreshStatus() as well refreshed twice.
                await merge.RefreshResolveUI().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                merge.LogWarning($"[Refresh] {ex.Message}");
            }
        }

        private static bool HasConflictMarkers(string output)
        {
            if (string.IsNullOrEmpty(output))
                return false;

            return output.IndexOf(
                       "Summary of conflicts",
                       StringComparison.OrdinalIgnoreCase) >= 0 ||
                   output.IndexOf(
                       "Tree conflict",
                       StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool TryConfirmForceSync(
            SVNMerge merge,
            string sourceInput)
        {
            // Confirmation is bound to this merge instance, project and
            // source. Previously any second click within 5 s executed,
            // even after switching project or changing the source, and
            // a negative elapsed time counted as confirmed.
            string key =
                (merge.SVNManager?.WorkingDir ?? string.Empty).Trim() + "\n" +
                (sourceInput ?? string.Empty).Trim();

            lock (ForceConfirmLock)
            {
                DateTime now = DateTime.UtcNow;
                double ageSeconds = (now - _pendingForceUtc).TotalSeconds;

                bool confirmed =
                    ReferenceEquals(_pendingForceMerge, merge) &&
                    string.Equals(_pendingForceKey, key, StringComparison.Ordinal) &&
                    ageSeconds >= 0 &&
                    ageSeconds <= 5;

                if (confirmed)
                {
                    _pendingForceMerge = null;
                    _pendingForceKey = null;
                    _pendingForceUtc = DateTime.MinValue;
                    merge._lastForceMergeClickTime = -10f;
                    return true;
                }

                _pendingForceMerge = merge;
                _pendingForceKey = key;
                _pendingForceUtc = now;
                return false;
            }
        }
    }
}
