using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SVN.Core
{
    /// <summary>
    /// Maintenance operations: Compare with trunk and Repair merge
    /// history (record-only mergeinfo on trunk).
    ///
    /// Safety rules that differ from the original implementation:
    /// - Compare validates mergeinfo output instead of treating
    ///   unparseable output as zero eligible revisions.
    /// - Repair never uses a snapshot from another branch, and an
    ///   invalid snapshot source falls through to the heuristic.
    /// - The heuristic only accepts reintegrate commits, collects all
    ///   candidate sources and aborts on ambiguity instead of taking
    ///   the newest generic "merge" commit.
    /// - Record-only is only reported as successful when eligible
    ///   revisions existed and mergeinfo actually became pending.
    /// </summary>
    internal static class SvnMergeMaintenanceOperations
    {
        private sealed class SourceDetermination
        {
            internal string SourceUrl;
            internal string SourceRepoPath;
            internal string Error = string.Empty;
        }

        private static readonly object RepairConfirmLock = new object();
        private static SVNMerge _pendingRepairMerge;
        private static string _pendingRepairKey;
        private static DateTime _pendingRepairUtc = DateTime.MinValue;

        internal static async Task CompareWithTrunkAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            if (!IsManagerReady(merge, "CompareWithTrunk"))
                return;

            string workingDir = GetWorkingDir(merge);
            bool obstructionsJustDeleted = merge._obstructionsJustDeleted;

            if (!SvnMergeOperationSession.TryBegin(
                    merge,
                    "[CompareWithTrunk] Another operation is already in progress.",
                    out SvnMergeOperationSession session))
            {
                return;
            }

            using (session)
            {
                try
                {
                    await ExecuteCompareWithTrunkAsync(
                            session,
                            workingDir)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    merge.LogWarning("[CompareWithTrunk] Cancelled by user.");
                }
                catch (SvnPathException ex)
                {
                    merge.LogErrorLocal(
                        $"[CompareWithTrunk][Paths] {ex.Message}");
                }
                catch (Exception ex)
                {
                    merge.LogErrorLocal(
                        $"[CompareWithTrunk Error] {ex.Message}");
                }
            }

            // Read-only diagnostic: it must not clear the soft-revert
            // obstruction warning through the operation session.
            RestoreObstructionFlag(
                merge,
                workingDir,
                obstructionsJustDeleted);
        }

        private static async Task ExecuteCompareWithTrunkAsync(
            SvnMergeOperationSession session,
            string workingDir)
        {
            SVNMerge merge = session.Merge;
            CancellationToken token = session.Token;

            merge.LogInfo("========== COMPARE WITH TRUNK ==========");

            SvnMergeContext ctx = await SvnMergeContextResolver
                .ResolveAsync(merge, token)
                .ConfigureAwait(false);

            session.SetContext(ctx);

            if (!ValidateContext(merge, ctx, "CompareWithTrunk"))
                return;

            SetCachedWcRootFromAnchor(merge, ctx);

            string trunkUrl = (ctx.TrunkUrl ?? string.Empty).Trim().TrimEnd('/');
            string currentUrl =
                (ctx.CurrentUrl ?? string.Empty).Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(trunkUrl) ||
                string.IsNullOrWhiteSpace(currentUrl))
            {
                merge.LogErrorLocal(
                    "[CompareWithTrunk] Trunk or current URL is unavailable.");
                return;
            }

            merge.LogInfo($"[CompareWithTrunk] Trunk  : {trunkUrl}");
            merge.LogInfo($"[CompareWithTrunk] Current: {currentUrl}");
            merge.LogInfo($"[CompareWithTrunk] Anchor : {ctx.OpDir}");

            if (UrlsEqual(currentUrl, trunkUrl))
            {
                merge.LogInfo(
                    "[CompareWithTrunk] Already on configured trunk. " +
                    "Nothing to compare.");
                return;
            }

            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            if (pending == int.MaxValue)
            {
                merge.LogWarning(
                    "[CompareWithTrunk] Could not read anchor status; " +
                    "the comparison may include uncommitted mergeinfo.");
            }
            else if (pending > 0)
            {
                merge.LogWarning(
                    $"[CompareWithTrunk] Anchor has {pending} pending " +
                    "change(s); the comparison includes uncommitted mergeinfo.");
            }

            string incomingCommand =
                $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} " +
                "--show-revs eligible --non-interactive";

            string incomingOutput = await SvnMergeCommandRunner
                .RunWithHeartbeatAsync(
                    merge,
                    incomingCommand,
                    ctx.OpDir,
                    false,
                    token,
                    "CompareWithTrunk Incoming")
                .ConfigureAwait(false);

            if (!TryValidateMergeInfoOutput(
                    incomingOutput,
                    out string incomingError))
            {
                merge.LogErrorLocal(
                    "[CompareWithTrunk] Incoming mergeinfo failed: " +
                    incomingError);
                return;
            }

            string outgoingCommand =
                $"mergeinfo . {SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} " +
                "--show-revs eligible --non-interactive";

            string outgoingOutput = await SvnMergeCommandRunner
                .RunWithHeartbeatAsync(
                    merge,
                    outgoingCommand,
                    ctx.OpDir,
                    false,
                    token,
                    "CompareWithTrunk Outgoing")
                .ConfigureAwait(false);

            if (!TryValidateMergeInfoOutput(
                    outgoingOutput,
                    out string outgoingError))
            {
                merge.LogErrorLocal(
                    "[CompareWithTrunk] Outgoing mergeinfo failed: " +
                    outgoingError);
                return;
            }

            if (!ProjectUnchanged(merge, workingDir, "CompareWithTrunk"))
            {
                merge.LogWarning(
                    "[CompareWithTrunk] Results below refer to the anchor " +
                    "captured before the project change.");
            }

            long incomingCount =
                SvnMergeRevisionParser.CountRevisions(incomingOutput);
            long outgoingCount =
                SvnMergeRevisionParser.CountRevisions(outgoingOutput);

            merge.LogInfo(
                $"[CompareWithTrunk] Incoming from trunk: " +
                $"{incomingCount} revision(s) " +
                SvnMergeRevisionParser.FormatMergeInfoSummary(incomingOutput));
            merge.LogInfo(
                $"[CompareWithTrunk] Outgoing to trunk  : " +
                $"{outgoingCount} revision(s) " +
                SvnMergeRevisionParser.FormatMergeInfoSummary(outgoingOutput));

            if (incomingCount == 0 && outgoingCount == 0)
            {
                merge.LogSuccess(
                    "[CompareWithTrunk] Fully synchronized with trunk.");
            }
            else if (incomingCount > 0 && outgoingCount == 0)
            {
                merge.LogWarning(
                    "[CompareWithTrunk] Branch is behind trunk. " +
                    "Sync merge is available.");
            }
            else if (incomingCount == 0 && outgoingCount > 0)
            {
                merge.LogSuccess(
                    "[CompareWithTrunk] No incoming changes from trunk.");
                merge.LogWarning(
                    "[CompareWithTrunk] Branch is ahead of trunk; " +
                    "its changes have not been reintegrated.");
            }
            else
            {
                merge.LogWarning(
                    "[CompareWithTrunk] Divergence detected: trunk and " +
                    "branch both contain changes the other does not have.");
            }
        }

        internal static async Task RepairMergeHistoryAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            if (merge.SVNManager == null ||
                merge.SVNUI == null ||
                !merge.IsReady())
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] SVN Manager, UI or WorkingDir " +
                    "is not initialized.");
                return;
            }

            if (merge._obstructionsJustDeleted)
            {
                merge.LogErrorLocal("[Blocked] Invalid action sequence.");
                merge.LogWarning(
                    "You just deleted tree obstructions (Soft Revert). " +
                    "You MUST click 'Revert to HEAD' or 'Commit' right now.");
                merge.LogWarning(
                    "Do NOT run 'Repair Merge History' in this state.");
                return;
            }

            string workingDir = GetWorkingDir(merge);
            bool obstructionsJustDeleted = merge._obstructionsJustDeleted;

            if (!TryConfirmRepairMergeHistory(merge, workingDir))
            {
                merge.LogWarningBlock(
                    "Repair Merge History",
                    "This will record mergeinfo on trunk as if the source " +
                    "branch had been fully merged (record-only).\n" +
                    "Use it only after an incomplete reintegrate.\n" +
                    "Press the button again within 5 seconds to confirm.");
                return;
            }

            if (!SvnMergeOperationSession.TryBegin(
                    merge,
                    "[RepairMergeHistory] Another operation is already in progress.",
                    out SvnMergeOperationSession session))
            {
                return;
            }

            using (session)
            {
                try
                {
                    await ExecuteRepairMergeHistoryAsync(
                            session,
                            workingDir)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    merge.LogWarning(
                        "[RepairMergeHistory] Cancelled by user.");
                    await session.CleanupAfterCancelAsync()
                        .ConfigureAwait(false);
                }
                catch (SvnPathException ex)
                {
                    merge.LogErrorLocal(
                        $"[RepairMergeHistory][Paths] {ex.Message}");
                }
                catch (Exception ex)
                {
                    merge.LogErrorLocal(
                        $"[RepairMergeHistory Error] {ex.Message}");
                }
            }

            // Repair records mergeinfo; the user still has to review
            // and commit it, so it never clears the obstruction state.
            RestoreObstructionFlag(
                merge,
                workingDir,
                obstructionsJustDeleted);
        }

        private static async Task<bool> ExecuteRepairMergeHistoryAsync(
            SvnMergeOperationSession session,
            string workingDir)
        {
            SVNMerge merge = session.Merge;
            CancellationToken token = session.Token;

            merge.LogInfo("========== REPAIR MERGE HISTORY ==========");

            await merge.SVNManager.CancelBackgroundTasksAsync()
                .ConfigureAwait(false);

            SvnMergeContext ctx = await SvnMergeContextResolver
                .ResolveAsync(merge, token)
                .ConfigureAwait(false);

            session.SetContext(ctx);

            if (!ValidateContext(merge, ctx, "RepairMergeHistory"))
                return false;

            SetCachedWcRootFromAnchor(merge, ctx);
            await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

            if (!ProjectUnchanged(merge, workingDir, "RepairMergeHistory"))
                return false;

            string trunkUrl = (ctx.TrunkUrl ?? string.Empty).Trim().TrimEnd('/');
            string currentUrl =
                (ctx.CurrentUrl ?? string.Empty).Trim().TrimEnd('/');

            merge.LogInfo($"[RepairMergeHistory] Trunk  : {trunkUrl}");
            merge.LogInfo($"[RepairMergeHistory] Current: {currentUrl}");
            merge.LogInfo($"[RepairMergeHistory] Anchor : {ctx.OpDir}");

            if (string.IsNullOrWhiteSpace(trunkUrl) ||
                !UrlsEqual(currentUrl, trunkUrl))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] This operation must be performed " +
                    "on configured trunk.");
                return false;
            }

            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            if (pending != 0)
            {
                merge.LogWarningBlock(
                    "Repair Merge History Blocked",
                    pending == int.MaxValue
                        ? "Could not read anchor status."
                        : "Working copy anchor contains uncommitted changes.\n" +
                          "Commit or revert them before repairing mergeinfo.");
                return false;
            }

            await SvnMergeCommandRunner.RunUpdateOrThrowAsync(
                    merge,
                    ctx.OpDir,
                    token,
                    "RepairMergeHistory Update")
                .ConfigureAwait(false);

            int pendingAfterUpdate = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            if (pendingAfterUpdate != 0)
            {
                merge.LogWarningBlock(
                    "Repair Merge History Blocked",
                    pendingAfterUpdate == int.MaxValue
                        ? "Could not read anchor status after update."
                        : "Update left uncommitted changes in the anchor.");
                return false;
            }

            if (!ProjectUnchanged(merge, workingDir, "RepairMergeHistory"))
                return false;

            SourceDetermination determination =
                await DetermineRepairSourceAsync(
                        merge,
                        ctx,
                        trunkUrl,
                        currentUrl,
                        token)
                    .ConfigureAwait(false);

            if (determination == null ||
                string.IsNullOrWhiteSpace(determination.SourceUrl) ||
                string.IsNullOrWhiteSpace(determination.SourceRepoPath))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Could not determine source branch" +
                    (string.IsNullOrWhiteSpace(determination?.Error)
                        ? "."
                        : ": " + determination.Error));
                return false;
            }

            string sourceUrl = determination.SourceUrl.Trim().TrimEnd('/');
            string sourceRepoPath =
                NormalizeRepoPath(determination.SourceRepoPath);

            merge.LogInfo($"[RepairMergeHistory] Source : {sourceUrl}");

            if (string.Equals(
                    sourceRepoPath,
                    ctx.Wc?.RepoPath,
                    StringComparison.Ordinal) ||
                UrlsEqual(sourceUrl, currentUrl))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Source is trunk itself; " +
                    "nothing to repair.");
                return false;
            }

            if (!await SvnMergeContextResolver
                    .RepositoriesMatchAsync(ctx, sourceUrl, token)
                    .ConfigureAwait(false))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Repository UUID mismatch " +
                    "or unavailable.");
                return false;
            }

            if (!await SvnMergeGuard.EnsureAncestryAsync(
                    merge,
                    ctx,
                    sourceRepoPath,
                    "RepairMergeHistory",
                    token)
                    .ConfigureAwait(false))
            {
                return false;
            }

            if (!await RefreshContextAfterAncestryAsync(
                    merge,
                    session,
                    ctx,
                    sourceRepoPath,
                    token)
                    .ConfigureAwait(false))
            {
                return false;
            }

            trunkUrl = (ctx.TrunkUrl ?? string.Empty).Trim().TrimEnd('/');
            currentUrl = (ctx.CurrentUrl ?? string.Empty).Trim().TrimEnd('/');

            if (!UrlsEqual(currentUrl, trunkUrl))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Ancestry auto-anchor changed " +
                    "the working copy away from trunk; aborting.");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(ctx.SourceUrl))
            {
                string canonicalRepoPath = SvnMergeContextResolver
                    .RepoPathFromUrl(ctx.SourceUrl, ctx.RepoRoot);

                if (string.Equals(
                        NormalizeRepoPath(canonicalRepoPath ?? string.Empty),
                        sourceRepoPath,
                        StringComparison.Ordinal))
                {
                    sourceUrl = ctx.SourceUrl.Trim().TrimEnd('/');
                }
            }

            int pendingBeforeRecord = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, token)
                .ConfigureAwait(false);

            if (pendingBeforeRecord != 0)
            {
                merge.LogWarningBlock(
                    "Repair Merge History Blocked",
                    pendingBeforeRecord == int.MaxValue
                        ? "Could not read anchor status before record-only."
                        : "Anchor became dirty before record-only.");
                return false;
            }

            long eligibleCount = await GetEligibleCountAsync(
                    merge,
                    ctx,
                    sourceUrl,
                    token)
                .ConfigureAwait(false);

            if (eligibleCount < 0)
                return false;

            if (eligibleCount == 0)
            {
                merge.LogInfo(
                    "[RepairMergeHistory] No eligible revisions from the " +
                    "source branch. Mergeinfo is already complete; " +
                    "nothing was changed.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            merge.LogInfo(
                $"[RepairMergeHistory] Eligible revisions to record: " +
                eligibleCount);

            if (!ProjectUnchanged(merge, workingDir, "RepairMergeHistory"))
                return false;

            string command =
                $"merge --record-only " +
                $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                "--non-interactive --accept postpone";

            merge.LogInfo($"[RepairMergeHistory] Executing: svn {command}");

            merge._hadLocalChangesBeforeMerge = false;
            merge._mergeCommandStarted = true;

            string output;

            try
            {
                output = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                        merge,
                        command,
                        ctx.OpDir,
                        true,
                        token,
                        "RepairMergeHistory")
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogRepairCommandException(merge, ex);
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                LogRepairCommandException(
                    merge,
                    new InvalidOperationException(output ?? svnError));
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (token.IsCancellationRequested)
            {
                merge.LogWarning(
                    "[RepairMergeHistory] Cancel arrived after the " +
                    "record-only command finished; processing its result.");
            }

            SVNMerge.MergeFileResult parsed =
                SvnMergeOutputParser.Parse(output) ??
                new SVNMerge.MergeFileResult();

            if (parsed.Conflicts > 0 ||
                parsed.HasTreeConflicts ||
                parsed.Skipped > 0)
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Record-only did not complete " +
                    $"cleanly (Conflicts: {parsed.Conflicts}, " +
                    $"Tree: {parsed.HasTreeConflicts}, " +
                    $"Skipped: {parsed.Skipped}).");
                merge.LogWarning(
                    "Review the anchor manually before committing mergeinfo.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            int pendingAfter = await SvnMergeGuard
                .CountPendingChangesAsync(ctx.OpDir, CancellationToken.None)
                .ConfigureAwait(false);

            if (pendingAfter == 0)
            {
                merge.LogWarningBlock(
                    "Repair Merge History Produced No Changes",
                    "Eligible revisions existed, but record-only left no " +
                    "pending mergeinfo change.\nNothing was repaired; " +
                    "verify subtree mergeinfo manually.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            if (pendingAfter == int.MaxValue)
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Record-only ran, but anchor " +
                    "status could not be read. Verify mergeinfo manually.");
                await RefreshAfterOperationAsync(merge).ConfigureAwait(false);
                return false;
            }

            await RefreshAfterOperationAsync(merge).ConfigureAwait(false);

            merge.LogSuccess(
                "[RepairMergeHistory] Mergeinfo successfully recorded.");
            merge.LogWarning(
                "[RepairMergeHistory] Review the mergeinfo change and " +
                "commit it manually.");
            return true;
        }

        private static async Task<SourceDetermination> DetermineRepairSourceAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string trunkUrl,
            string currentUrl,
            CancellationToken token)
        {
            merge._snapshotManager.LoadFromFile();

            if (merge._snapshotManager.HasRollbackPoint)
            {
                string snapshotSource =
                    merge._snapshotManager.LastMergeSource?.Trim();
                string snapshotWorkingCopyUrl =
                    merge._snapshotManager.LastMergeWorkingCopyUrl?.Trim();

                string snapshotRepoPath = string.IsNullOrWhiteSpace(snapshotSource)
                    ? null
                    : SvnMergeContextResolver.RepoPathFromUrl(
                        snapshotSource,
                        ctx.RepoRoot);

                bool snapshotBelongsToTrunk =
                    string.IsNullOrWhiteSpace(snapshotWorkingCopyUrl) ||
                    UrlsEqual(snapshotWorkingCopyUrl, currentUrl);

                bool snapshotSourceUsable =
                    snapshotBelongsToTrunk &&
                    !string.IsNullOrWhiteSpace(snapshotRepoPath) &&
                    !string.Equals(
                        NormalizeRepoPath(snapshotRepoPath),
                        ctx.Wc?.RepoPath,
                        StringComparison.Ordinal) &&
                    !UrlsEqual(snapshotSource, currentUrl);

                if (snapshotSourceUsable)
                {
                    if (string.IsNullOrWhiteSpace(snapshotWorkingCopyUrl))
                    {
                        merge.LogWarning(
                            "[RepairMergeHistory] Using legacy snapshot " +
                            "source without a working-copy URL.");
                    }
                    else
                    {
                        merge.LogInfo(
                            "[RepairMergeHistory] Using source branch " +
                            "from rollback snapshot.");
                    }

                    return new SourceDetermination
                    {
                        SourceUrl = snapshotSource.TrimEnd('/'),
                        SourceRepoPath = NormalizeRepoPath(snapshotRepoPath)
                    };
                }

                merge.LogWarning(
                    "[RepairMergeHistory] Rollback snapshot does not " +
                    "describe a usable source for trunk; trying log heuristic.");
            }

            return await DetermineSourceBranchFromLogAsync(
                    merge,
                    ctx,
                    trunkUrl,
                    token)
                .ConfigureAwait(false);
        }

        private static async Task<long> GetEligibleCountAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceUrl,
            CancellationToken token)
        {
            string command =
                $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                "--show-revs eligible --non-interactive";

            string output = await SvnMergeCommandRunner
                .RunWithHeartbeatAsync(
                    merge,
                    command,
                    ctx.OpDir,
                    false,
                    token,
                    "RepairMergeHistory Eligible")
                .ConfigureAwait(false);

            if (!TryValidateMergeInfoOutput(output, out string error))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Eligible mergeinfo failed: " + error);
                return -1;
            }

            return SvnMergeRevisionParser.CountRevisions(output);
        }

        private static bool TryValidateMergeInfoOutput(
            string output,
            out string error)
        {
            error = string.Empty;

            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                error = svnError;
                return false;
            }

            foreach (string rawLine in (output ?? string.Empty).Split(
                         new[] { '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();

                if (line.Length == 0)
                    continue;

                string candidate = line.EndsWith(
                    "*",
                    StringComparison.Ordinal)
                    ? line.Substring(0, line.Length - 1)
                    : line;

                if (SvnMergeRevisionParser
                        .ParseRevisionRanges(candidate)
                        .Count == 0)
                {
                    error = "unparseable mergeinfo output: " + line;
                    return false;
                }
            }

            return true;
        }

        private static void LogRepairCommandException(
            SVNMerge merge,
            Exception exception)
        {
            if (SvnMergeCommandRunner.IsTreeConflictError(exception))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Blocked by tree conflicts: " +
                    exception.Message);
                return;
            }

            if (SvnMergeCommandRunner.IsAncestryError(exception))
            {
                SvnMergeGuard.LogAncestryFailure(
                    merge,
                    "RepairMergeHistory",
                    exception);
                return;
            }

            merge.LogErrorLocal(
                $"[RepairMergeHistory] SVN error: {exception.Message}");
        }

        private static async Task<SourceDetermination>
            DetermineSourceBranchFromLogAsync(
                SVNMerge merge,
                SvnMergeContext ctx,
                string trunkUrl,
                CancellationToken token)
        {
            try
            {
                string logCommand =
                    "log --stop-on-copy --xml --verbose -l 20 " +
                    $"{SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} " +
                    "--non-interactive";

                string logXml = await SvnMergeCommandRunner
                    .RunWithHeartbeatAsync(
                        merge,
                        logCommand,
                        ctx.OpDir,
                        false,
                        token,
                        "RepairMergeHistory Log")
                    .ConfigureAwait(false);

                string logError =
                    SvnMergeCommandRunner.ExtractSvnError(logXml);

                if (!string.IsNullOrEmpty(logError))
                {
                    return new SourceDetermination
                    {
                        Error = "svn log failed: " + logError
                    };
                }

                List<long> candidateRevisions =
                    FindReintegrateCandidateRevisions(logXml, ctx.Paths);

                if (candidateRevisions.Count == 0)
                {
                    return new SourceDetermination
                    {
                        Error =
                            "no reintegrate commit touching trunk mergeinfo " +
                            "was found in the last 20 trunk revisions."
                    };
                }

                // svn log is newest-first. Older reintegrates of other
                // branches are normal history, not ambiguity; only the
                // newest reintegrate commit can identify the source.
                // Ambiguity inside that one commit still aborts below.
                long revision = candidateRevisions[0];

                string diffCommand =
                    $"diff -c {revision} --properties-only " +
                    "--depth empty --non-interactive .";

                string diff = await SvnMergeCommandRunner
                    .RunWithHeartbeatAsync(
                        merge,
                        diffCommand,
                        ctx.OpDir,
                        false,
                        token,
                        "RepairMergeHistory Diff")
                    .ConfigureAwait(false);

                string diffError =
                    SvnMergeCommandRunner.ExtractSvnError(diff);

                if (!string.IsNullOrEmpty(diffError))
                {
                    return new SourceDetermination
                    {
                        Error =
                            $"svn diff -c {revision} failed: {diffError}"
                    };
                }

                var sourceRepoPaths = new HashSet<string>(
                    ExtractAddedMergeInfoSourcePaths(diff, ctx.Paths),
                    StringComparer.Ordinal);

                if (sourceRepoPaths.Count == 0)
                {
                    return new SourceDetermination
                    {
                        Error =
                            "the newest reintegrate candidate contained " +
                            "no added branch/tag mergeinfo at the trunk root."
                    };
                }

                if (sourceRepoPaths.Count > 1)
                {
                    return new SourceDetermination
                    {
                        Error =
                            "multiple possible source branches were found " +
                            "in the newest reintegrate commit (" +
                            string.Join(
                                ", ",
                                sourceRepoPaths
                                    .OrderBy(path => path, StringComparer.Ordinal)
                                    .Select(path => "/" + path)) +
                            "); refusing to guess."
                    };
                }

                string sourceRepoPath = sourceRepoPaths.Single();
                string sourceUrl = SvnLayoutResolver.BuildUrl(
                    ctx.RepoRoot,
                    sourceRepoPath);

                if (string.IsNullOrWhiteSpace(sourceUrl))
                {
                    return new SourceDetermination
                    {
                        Error = "could not build source URL for /" +
                                sourceRepoPath + "."
                    };
                }

                merge.LogInfo(
                    "[RepairMergeHistory] Source branch determined " +
                    "from reintegrate log heuristic.");

                return new SourceDetermination
                {
                    SourceUrl = sourceUrl,
                    SourceRepoPath = sourceRepoPath
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                merge.LogWarning(
                    $"[RepairMergeHistory] Heuristic failed: {ex.Message}");
                return new SourceDetermination { Error = ex.Message };
            }
        }

        private static List<long> FindReintegrateCandidateRevisions(
            string logXml,
            SvnPathSettings paths)
        {
            var revisions = new List<long>();

            if (string.IsNullOrWhiteSpace(logXml) || paths == null)
                return revisions;

            int xmlStart = logXml.IndexOf('<');

            if (xmlStart < 0)
                return revisions;

            string xml = logXml.Substring(xmlStart);

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            var doc = new XmlDocument { XmlResolver = null };

            using (var stringReader = new StringReader(xml))
            using (XmlReader reader = XmlReader.Create(stringReader, settings))
            {
                doc.Load(reader);
            }

            string trunkPath = "/" + NormalizeRepoPath(paths.TrunkRepoPath);

            foreach (XmlNode entry in doc.SelectNodes("log/logentry"))
            {
                if (!long.TryParse(
                        entry.Attributes?["revision"]?.Value,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out long revision) ||
                    revision <= 0)
                {
                    continue;
                }

                string message = entry.SelectSingleNode("msg")?.InnerText;

                if (!IsReintegrateMessage(message, paths))
                    continue;

                bool trunkMergeInfoChanged = false;

                foreach (XmlNode pathNode in
                         entry.SelectNodes("paths/path"))
                {
                    string changedPath = NormalizeRepoPath(
                        pathNode.InnerText ?? string.Empty);
                    string expectedPath = NormalizeRepoPath(trunkPath);

                    string action =
                        pathNode.Attributes?["action"]?.Value;
                    string propMods =
                        pathNode.Attributes?["prop-mods"]?.Value;

                    if (string.Equals(
                            changedPath,
                            expectedPath,
                            StringComparison.Ordinal) &&
                        string.Equals(
                            action,
                            "M",
                            StringComparison.Ordinal) &&
                        string.Equals(
                            propMods,
                            "true",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        trunkMergeInfoChanged = true;
                        break;
                    }
                }

                if (trunkMergeInfoChanged &&
                    !revisions.Contains(revision))
                {
                    revisions.Add(revision);
                }
            }

            return revisions;
        }

        private static bool IsReintegrateMessage(
            string message,
            SvnPathSettings paths)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            string lower = message.ToLowerInvariant();

            if (lower.IndexOf("reintegrat", StringComparison.Ordinal) >= 0)
                return true;

            string trunkRepoPath = NormalizeRepoPath(paths?.TrunkRepoPath);
            string trunkLeaf = trunkRepoPath.Split('/').LastOrDefault();

            // A generic "merge" commit may be a cherry-pick into trunk.
            // Record-only for the whole branch would then incorrectly
            // mark every remaining branch revision as merged.
            return string.Equals(
                       trunkLeaf,
                       "trunk",
                       StringComparison.OrdinalIgnoreCase) &&
                   lower.IndexOf("merge", StringComparison.Ordinal) >= 0 &&
                   lower.IndexOf(
                       "into trunk",
                       StringComparison.Ordinal) >= 0;
        }

        private static IEnumerable<string> ExtractAddedMergeInfoSourcePaths(
            string diff,
            SvnPathSettings paths)
        {
            var result = new HashSet<string>(StringComparer.Ordinal);

            if (string.IsNullOrWhiteSpace(diff) || paths == null)
                return result;

            bool inMergeInfo = false;

            foreach (string rawLine in diff.Split(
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

                if (!inMergeInfo ||
                    line.Length < 2 ||
                    line[0] != '+')
                {
                    continue;
                }

                string candidate = line.Substring(1).Trim();

                if (!candidate.StartsWith("/", StringComparison.Ordinal) ||
                    !TryParseMergeInfoLine(candidate, out string repoPath))
                {
                    continue;
                }

                if (IsDirectBranchOrTagPath(repoPath, paths) ||
                    IsConfiguredMergeSourcePath(repoPath, paths))
                {
                    result.Add(repoPath);
                }
            }

            return result;
        }

        private static bool IsDirectBranchOrTagPath(
            string repoPath,
            SvnPathSettings paths)
        {
            return IsDirectChild(repoPath, paths.BranchesRepoPath) ||
                   IsDirectChild(repoPath, paths.TagsRepoPath);
        }

        private static bool IsDirectChild(string repoPath, string parent)
        {
            string child = NormalizeRepoPath(repoPath);
            string container = NormalizeRepoPath(parent);

            if (child.Length == 0 || container.Length == 0)
                return false;

            string prefix = container + "/";

            if (!child.StartsWith(prefix, StringComparison.Ordinal))
                return false;

            string remainder = child.Substring(prefix.Length);
            return remainder.Length > 0 &&
                   remainder.IndexOf('/') < 0;
        }

        private static bool IsConfiguredMergeSourcePath(
            string repoPath,
            SvnPathSettings paths)
        {
            string configured = NormalizeRepoPath(paths?.MergeSourcePath);

            return configured.Length > 0 &&
                   string.Equals(
                       NormalizeRepoPath(repoPath),
                       configured,
                       StringComparison.Ordinal);
        }

        private static bool TryParseMergeInfoLine(
            string candidate,
            out string repoPath)
        {
            repoPath = null;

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
                        character != ' '))
                {
                    continue;
                }

                if (SvnMergeRevisionParser
                        .ParseRevisionRanges(suffix)
                        .Count == 0)
                {
                    continue;
                }

                string path = candidate.Substring(0, colon).Trim();

                if (!path.StartsWith("/", StringComparison.Ordinal))
                    continue;

                repoPath = NormalizeRepoPath(path);
                return repoPath.Length > 0;
            }

            return false;
        }

        private static bool TryConfirmRepairMergeHistory(
            SVNMerge merge,
            string workingDir)
        {
            string key = (workingDir ?? string.Empty).Trim();

            lock (RepairConfirmLock)
            {
                DateTime now = DateTime.UtcNow;
                double ageSeconds = (now - _pendingRepairUtc).TotalSeconds;

                bool confirmed =
                    ReferenceEquals(_pendingRepairMerge, merge) &&
                    string.Equals(
                        _pendingRepairKey,
                        key,
                        StringComparison.Ordinal) &&
                    ageSeconds >= 0 &&
                    ageSeconds <= 5;

                if (confirmed)
                {
                    _pendingRepairMerge = null;
                    _pendingRepairKey = null;
                    _pendingRepairUtc = DateTime.MinValue;
                    merge._lastRepairMergeClickTime = -10f;
                    return true;
                }

                _pendingRepairMerge = merge;
                _pendingRepairKey = key;
                _pendingRepairUtc = now;
                return false;
            }
        }

        private static async Task<bool> RefreshContextAfterAncestryAsync(
            SVNMerge merge,
            SvnMergeOperationSession session,
            SvnMergeContext ctx,
            string sourceRepoPath,
            CancellationToken token)
        {
            string ancestrySourceRepoPath =
                NormalizeRepoPath(ctx.SourceRepoPath ?? string.Empty);

            if (!string.IsNullOrWhiteSpace(ancestrySourceRepoPath) &&
                !string.Equals(
                    ancestrySourceRepoPath,
                    NormalizeRepoPath(sourceRepoPath),
                    StringComparison.Ordinal))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Ancestry resolved a different " +
                    $"source ('{ancestrySourceRepoPath}') than selected " +
                    $"('{sourceRepoPath}'); aborting.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(ctx.OpDir) ||
                !Directory.Exists(ctx.OpDir))
            {
                merge.LogErrorLocal(
                    "[RepairMergeHistory] Operation directory became unavailable.");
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
                ctx.TrunkUrl = SvnLayoutResolver.BuildUrl(
                    ctx.RepoRoot,
                    ctx.Paths.TrunkRepoPath);
                session.SetContext(ctx);
                SetCachedWcRootFromAnchor(merge, ctx);
            }

            return ValidateContext(merge, ctx, "RepairMergeHistory");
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

        private static bool IsManagerReady(
            SVNMerge merge,
            string operationName)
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
                $"[{operationName}] Project changed during the operation.");
            return false;
        }

        private static void RestoreObstructionFlag(
            SVNMerge merge,
            string workingDir,
            bool obstructionsJustDeleted)
        {
            if (!obstructionsJustDeleted)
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

        private static bool UrlsEqual(string left, string right)
        {
            return string.Equals(
                SVNMerge.Normalize(left),
                SVNMerge.Normalize(right),
                StringComparison.Ordinal);
        }
    }
}
