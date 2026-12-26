using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using UnityEngine;

namespace SVN.Core
{
    public static class SvnMergeOperations
    {
        private const int MaxUndoListRevisions = 1000;

        // =====================================================================
        // KONTEKST ŚCIEŻEK — jedno źródło prawdy: SvnPathSettings (Settings UI)
        // =====================================================================

        private sealed class MergeContext
        {
            public SvnPathSettings Paths;
            public string OpDir;        // anchor: WorkingDir + WcAnchorLocalPath
            public string RepoRoot;
            public string TrunkUrl;
            public string CurrentUrl;
            public SvnWcInfo Wc;
        }

        private static string ResolveOpDir(SVNMerge merge)
        {
            try
            {
                return SvnPathSettings.Load().GetOperationDir(merge.SVNManager.WorkingDir);
            }
            catch (Exception ex)
            {
                merge.LogWarning($"[Paths] Nie udało się użyć anchora ({ex.Message}); używam WorkingDir.");
                return merge.SVNManager.WorkingDir;
            }
        }

        private static async Task<MergeContext> ResolveContextAsync(
            SVNMerge merge,
            CancellationToken token)
        {
            SvnPathSettings paths = SvnPathSettings.Load();
            string opDir = paths.GetOperationDir(merge.SVNManager.WorkingDir);

            SvnWcInfo wc;

            try
            {
                wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SvnPathException(
                    $"Nie udało się odczytać 'svn info' w '{opDir}': {ex.Message}\n" +
                    "Sprawdź Settings > Path Settings > WC anchor.");
            }

            string repoRoot =
                !paths.AutoDetectRepoRoot && !string.IsNullOrWhiteSpace(paths.RepoRootUrl)
                    ? paths.RepoRootUrl.Trim().TrimEnd('/')
                    : (wc.RepoRoot ?? string.Empty).Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                repoRoot = (await merge.GetRepoRootSafeAsync(token).ConfigureAwait(false))
                           ?.Trim().TrimEnd('/');
            }

            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new SvnPathException("Repo root nieznany. Ustaw go w Settings > Path Settings (lub kliknij Detect).");

            if (string.IsNullOrWhiteSpace(wc.Url))
                throw new SvnPathException("Nie udało się ustalić URL working copy (anchor wskazuje na katalog poza WC?).");

            paths.RepoRootUrl = repoRoot;

            return new MergeContext
            {
                Paths = paths,
                OpDir = opDir,
                RepoRoot = repoRoot,
                TrunkUrl = SvnLayoutResolver.BuildUrl(repoRoot, paths.TrunkRepoPath),
                CurrentUrl = wc.Url,
                Wc = wc
            };
        }

        /// Goła nazwa → kandydaci (branches/tags). Wymagamy jednoznaczności.
        private static async Task<string> ResolveSourceRepoPathAsync(
            SVNMerge merge,
            MergeContext ctx,
            string sourceInput,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(sourceInput))
                throw new SvnPathException("Nie wybrano źródła merge (dropdown / Source input jest pusty).");

            List<string> candidates = SvnLayoutResolver.GetBareNameCandidates(sourceInput, ctx.Paths);

            if (candidates.Count == 1)
                return candidates[0];

            List<string> existing = new List<string>();

            foreach (string candidate in candidates)
            {
                string url = SvnLayoutResolver.BuildUrl(ctx.RepoRoot, candidate);

                if (await RemotePathExistsAsync(url, ctx.OpDir, token).ConfigureAwait(false))
                    existing.Add(candidate);
            }

            if (existing.Count == 1)
                return existing[0];

            if (existing.Count > 1)
                throw new SvnPathException(
                    $"Nazwa '{sourceInput}' jest niejednoznaczna. Wpisz pełną ścieżkę repo-relative:\n" +
                    string.Join("\n", existing.Select(p => "  " + p)));

            throw new SvnPathException(
                $"Nie znaleziono '{sourceInput}'. Sprawdzone ścieżki:\n" +
                string.Join("\n", candidates.Select(p => "  " + p)) +
                "\nWpisz pełną ścieżkę repo-relative (np. 'branches/New') albo popraw Layout w Settings.");
        }

        private static async Task<bool> RemotePathExistsAsync(
            string url,
            string opDir,
            CancellationToken token)
        {
            string output = await SvnRunner.RunAsync(
                $"info --xml --non-interactive {SvnMergeUrlResolver.EscapeSvnArg(url)}",
                opDir,
                false,
                token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(output) || IsSvnErrorOutput(output))
                return false;

            try
            {
                XmlDocument document = new XmlDocument();
                document.LoadXml(output);
                return document.SelectSingleNode("info/entry") != null;
            }
            catch (XmlException)
            {
                return false;
            }
        }

        // =====================================================================
        // BRAMKA ANCESTRY — bez bypassu. blockOnFailure=false tylko dla dry-run.
        // =====================================================================

        private static async Task<bool> EnsureAncestryAsync(
            SVNMerge merge,
            MergeContext ctx,
            string sourceRepoPath,
            string tag,
            bool blockOnFailure,
            CancellationToken token)
        {
            SvnAncestryReport report = await SvnAncestryGate.ValidateAsync(
                ctx.OpDir,
                ctx.Paths,
                sourceRepoPath,
                token).ConfigureAwait(false);

            foreach (string info in report.Info)
                merge.LogInfo($"[{tag}][Ancestry] {info}");

            foreach (string warning in report.Warnings)
                merge.LogWarning($"[{tag}][Ancestry] {warning}");

            if (report.Ok)
                return true;

            foreach (string error in report.Errors)
                merge.LogErrorLocal($"[{tag}][Ancestry] {error}");

            merge.LogWarning(
                $"[{tag}] Sprawdź Settings > Path Settings:\n" +
                $"  Repo root : {ctx.RepoRoot}\n" +
                $"  WC anchor : '{ctx.Paths.WcAnchorLocalPath}'\n" +
                $"  Layout    : trunk='{ctx.Paths.TrunkPath}', branches='{ctx.Paths.BranchesPath}', tags='{ctx.Paths.TagsPath}'\n" +
                $"  Source    : {sourceRepoPath}");

            if (blockOnFailure)
            {
                merge.LogErrorLocal(
                    $"[{tag}] Przerwano. Nie ma przełącznika 'ignore ancestry' — popraw ścieżki, nie obchodź checka.");
                return false;
            }

            merge.LogWarning($"[{tag}] Dry-run kontynuowany diagnostycznie — SVN może zgłosić E195012.");
            return true;
        }

        private static void LogAncestryFailure(SVNMerge merge, string tag, Exception ex)
        {
            merge.LogErrorLocal($"[{tag}] E195012 / ancestry: {ex.Message}");
            merge.LogWarning(
                $"[{tag}] To błąd konfiguracji ścieżki, nie coś do obejścia:\n" +
                "  1) WC anchor musi wskazywać root brancha (nie root repo / nie kontener 'branches')\n" +
                "  2) źródło musi dzielić linię historii z WC (svn copy, nie svn add)\n" +
                "  3) popraw Settings > Path Settings i uruchom ponownie.");
        }

        // =====================================================================
        // MERGE
        // =====================================================================

        public static async Task ExecuteMergeAsync(
            SVNMerge merge,
            string sourceInput,
            bool isDryRun)
        {
            if (merge == null)
                return;

            if (merge.SVNManager == null || merge.SVNUI == null)
            {
                merge.LogErrorLocal("[Error] SVN Manager or UI not initialized.");
                return;
            }

            if (!merge.TryStart())
            {
                merge.LogWarning("[Merge] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;
            bool snapshotSessionStarted = false;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                CancellationToken token = cts.Token;

                merge._mergeCommandStarted = false;
                merge._hadLocalChangesBeforeMerge = false;

                // UWAGA: HasPendingMergeChanges/EnsureWcRootAsync działają na WorkingDir modułu.
                await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

                merge._hadLocalChangesBeforeMerge =
                    await merge.HasPendingMergeChanges(token).ConfigureAwait(false);

                if (merge._hadLocalChangesBeforeMerge)
                {
                    merge.LogWarningBlock(
                        "MERGE BLOCKED",
                        "Working copy contains uncommitted changes.\n" +
                        "Commit, revert or cleanup before merging again.");
                    return;
                }

                MergeContext ctx = await ResolveContextAsync(merge, token).ConfigureAwait(false);

                string sourceRepoPath =
                    await ResolveSourceRepoPathAsync(merge, ctx, sourceInput, token).ConfigureAwait(false);

                string sourceUrl = SvnLayoutResolver.BuildUrl(ctx.RepoRoot, sourceRepoPath);

                merge.LogInfoBlock(
                    "MERGE SESSION START",
                    $"Source: {sourceUrl}\n" +
                    $"Target: {ctx.CurrentUrl}\n" +
                    $"Anchor: {ctx.OpDir}\n" +
                    $"Mode  : {(isDryRun ? "DRY RUN" : "LIVE MERGE")}");

                if (SVNMerge.Normalize(sourceUrl) == SVNMerge.Normalize(ctx.CurrentUrl))
                {
                    merge.LogErrorLocal("Cannot merge branch into itself.");
                    return;
                }

                if (!await RepositoriesMatchAsync(ctx, sourceUrl, token).ConfigureAwait(false))
                {
                    merge.LogErrorLocal("Repository UUID mismatch or unavailable.");
                    return;
                }

                if (!await EnsureAncestryAsync(
                        merge, ctx, sourceRepoPath, "Merge", !isDryRun, token).ConfigureAwait(false))
                    return;

                await RunWithHeartbeatAsync(
                    merge,
                    "update",
                    ctx.OpDir,
                    true,
                    token,
                    "Updating Working Copy").ConfigureAwait(false);

                bool sourceIsTrunk =
                    SVNMerge.Normalize(sourceUrl) == SVNMerge.Normalize(ctx.TrunkUrl);

                bool currentIsTrunk =
                    SVNMerge.Normalize(ctx.CurrentUrl) == SVNMerge.Normalize(ctx.TrunkUrl);

                if (!isDryRun &&
                    !await CheckMergeEligibilityAsync(
                        merge,
                        ctx,
                        sourceUrl,
                        sourceIsTrunk,
                        currentIsTrunk,
                        token).ConfigureAwait(false))
                {
                    return;
                }

                if (!isDryRun)
                {
                    merge._snapshotManager.ClearRollbackSnapshot();
                    snapshotSessionStarted = true;

                    if (!await TryCaptureMergeSnapshotAsync(
                            merge,
                            sourceUrl,
                            ctx.CurrentUrl,
                            ctx.OpDir,
                            token).ConfigureAwait(false))
                    {
                        merge.LogErrorLocal("[Merge] Aborted — could not determine merge range.");
                        return;
                    }
                }

                string output = await ExecuteMergeCommandAsync(
                        merge,
                        sourceUrl,
                        isDryRun,
                        ctx.OpDir,
                        token)
                    .ConfigureAwait(false);

                await ProcessMergeResultAsync(merge, output, isDryRun, token).ConfigureAwait(false);

                if (!isDryRun)
                {
                    await merge.SVNManager.RefreshStatus().ConfigureAwait(false);
                    await merge.RefreshResolveUI().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[Merge] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);

                if (snapshotSessionStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[Merge][Paths] {ex.Message}");
                merge.LogWarning("Ustaw ścieżki w Settings > Path Settings (Detect / WC anchor / Source).");

                if (snapshotSessionStarted && !merge._mergeCommandStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[Merge Error] {ex.Message}");

                if (snapshotSessionStarted && !merge._mergeCommandStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        // =====================================================================
        // UNDO / CANCEL LOCAL MERGE
        // =====================================================================

        public static async Task UndoLastMergeAsync(
            SVNMerge merge,
            bool autoCommit)
        {
            if (merge == null)
                return;

            if (!merge.TryStart())
            {
                merge.LogWarning("[Undo] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                merge._mergeCommandStarted = false;

                await ExecuteReverseMergeAsync(merge, false, autoCommit, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[Undo] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[Undo][Paths] {ex.Message}");
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal("[Undo Error] " + ex.Message);
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        public static async Task CancelLocalMergeAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            if (merge._obstructionsJustDeleted)
            {
                merge.LogErrorLocal("[Blocked] Invalid action sequence.");
                merge.LogWarning(
                    "You just deleted tree obstructions (Soft Revert). " +
                    "You MUST click 'Revert to HEAD' or 'Commit' right now.");
                merge.LogWarning("Do NOT run standard 'Cancel Local Merge' in this state.");
                return;
            }

            if (!merge.TryStart())
            {
                merge.LogWarning("[Cancel Local Merge] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                merge._mergeCommandStarted = false;

                await ExecuteReverseMergeAsync(merge, true, false, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[Cancel Local Merge] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[Cancel Local Merge][Paths] {ex.Message}");
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[Cancel Local Merge Error] {ex.Message}");
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        private static async Task ExecuteReverseMergeAsync(
            SVNMerge merge,
            bool isCancel,
            bool autoCommit,
            CancellationToken token)
        {
            string operationName = isCancel ? "CANCEL LOCAL MERGE" : "UNDO LAST MERGE";

            merge.LogInfo($"========== {operationName} ==========");

            if (!isCancel &&
                await merge.HasPendingMergeChanges(token).ConfigureAwait(false))
            {
                merge.LogWarningBlock(
                    $"{operationName} Blocked",
                    "Working copy contains uncommitted changes.\n" +
                    "Commit, revert, or otherwise clear the changes before continuing.");
                return;
            }

            await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

            MergeContext ctx = await ResolveContextAsync(merge, token).ConfigureAwait(false);

            merge._snapshotManager.LoadFromFile();

            if (!merge._snapshotManager.HasRollbackPoint ||
                string.IsNullOrWhiteSpace(merge._snapshotManager.LastMergeSource) ||
                string.IsNullOrWhiteSpace(merge._snapshotManager.LastMergeRevisionBefore) ||
                string.IsNullOrWhiteSpace(merge._snapshotManager.LastMergeRevisionAfter))
            {
                merge.LogWarning(
                    $"[{operationName}] No rollback point available. Perform a merge first.");
                return;
            }

            string source = merge._snapshotManager.LastMergeSource;
            string revisionBefore = merge._snapshotManager.LastMergeRevisionBefore;
            string revisionAfter = merge._snapshotManager.LastMergeRevisionAfter;
            string revisionList = merge._snapshotManager.LastMergeRevisionList;

            merge.LogInfo($"[{operationName}] Source : {source}");
            merge.LogInfo($"[{operationName}] Range  : r{revisionBefore} → r{revisionAfter}");
            merge.LogInfo($"[{operationName}] Anchor : {ctx.OpDir}");

            if (!string.IsNullOrWhiteSpace(revisionList))
                merge.LogInfo($"[{operationName}] Reversing revisions: {revisionList}");

            string snapshotWorkingCopyUrl = merge._snapshotManager.LastMergeWorkingCopyUrl;

            if (!string.IsNullOrWhiteSpace(snapshotWorkingCopyUrl))
            {
                if (string.IsNullOrWhiteSpace(ctx.CurrentUrl) ||
                    SVNMerge.Normalize(ctx.CurrentUrl) != SVNMerge.Normalize(snapshotWorkingCopyUrl))
                {
                    merge.LogErrorLocal(
                        $"[{operationName}] Rollback point belongs to a different branch; aborting.");
                    merge.LogWarning($"Snapshot branch : {snapshotWorkingCopyUrl}");
                    merge.LogWarning($"Current branch  : {ctx.CurrentUrl ?? "(unknown)"}");
                    merge.LogWarning(
                        "Jeśli używasz anchora, upewnij się że jest ten sam co w momencie merge.");
                    return;
                }
            }

            await RunWithHeartbeatAsync(
                merge,
                "update",
                ctx.OpDir,
                true,
                token,
                $"{operationName} Update").ConfigureAwait(false);

            string baseArgs = string.Empty;
            bool useList = false;

            if (!string.IsNullOrWhiteSpace(revisionList))
            {
                List<long> revisions = ParseStoredRevisionList(revisionList);

                if (revisions.Count > 0)
                {
                    baseArgs = BuildReverseRevisionCommand(revisions, source);
                    useList = true;
                }
            }

            if (!useList)
            {
                if (!long.TryParse(revisionBefore, out long before) ||
                    !long.TryParse(revisionAfter, out long after) ||
                    before == after)
                {
                    merge.LogErrorLocal($"[{operationName}] Cannot auto-undo this snapshot.");
                    return;
                }

                baseArgs =
                    $"merge -r {after}:{before} " +
                    $"{SvnMergeUrlResolver.EscapeSvnArg(source)} " +
                    "--non-interactive --accept postpone";
            }

            merge._mergeCommandStarted = true;

            string args = baseArgs;
            merge.LogInfo($"[{operationName}] Executing: svn {args}");

            string output;

            try
            {
                output = await SvnRunner.RunAsync(args, ctx.OpDir, true, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsMixedRevisionError(ex))
            {
                merge.LogWarning(
                    $"[{operationName}] Mixed-revision detected; retrying after update.");

                await SvnRunner.RunAsync("update", ctx.OpDir, true, token).ConfigureAwait(false);
                output = await SvnRunner.RunAsync(args, ctx.OpDir, true, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTreeConflictError(ex))
            {
                merge.LogErrorLocal($"[{operationName}] Operation blocked by tree conflicts.");
                merge.LogWarning("SVN cannot safely undo a merge that created tree conflicts.");
                merge.LogWarning("Resolve the tree obstructions or use 'Revert to HEAD'.");

                if (!isCancel)
                    throw;

                return;
            }
            catch (Exception ex) when (IsAncestryError(ex))
            {
                // BEZ --ignore-ancestry: reverse merge też musi dzielić historię.
                LogAncestryFailure(merge, operationName, ex);
                throw;
            }

            if (IsSvnErrorOutput(output))
            {
                merge.LogErrorLocal($"[{operationName}] SVN reported an error: {output.Trim()}");
                return;
            }

            if (autoCommit)
            {
                string message =
                    $"Undo merge from {source} (r{revisionBefore}→r{revisionAfter})";

                string commitOutput = await SvnRunner.RunAsync(
                    $"commit -m {SvnMergeUrlResolver.EscapeSvnArg(message)} --no-unlock",
                    ctx.OpDir,
                    true,
                    token).ConfigureAwait(false);

                if (IsSvnErrorOutput(commitOutput))
                {
                    merge.LogErrorLocal($"[{operationName}] Commit failed: {commitOutput.Trim()}");
                    return;
                }

                merge.LogSuccess($"[{operationName}] Changes committed automatically.");
            }

            merge._snapshotManager.ClearRollbackSnapshot();

            await merge.SVNManager.RefreshStatus().ConfigureAwait(false);
            await merge.RefreshResolveUI().ConfigureAwait(false);

            merge.LogSuccessBlock(
                $"{operationName} Complete",
                $"Successfully reverted merge of {source}");
        }

        // =====================================================================
        // RESET TO HEAD
        // =====================================================================

        public static async Task RevertToHeadAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            float elapsed = Time.unscaledTime - merge._lastRevertToHeadClickTime;

            if (elapsed > 5f)
            {
                merge._lastRevertToHeadClickTime = Time.unscaledTime;
                merge.LogWarningBlock(
                    "Reset to HEAD",
                    "This will discard ALL local changes and update to the latest repository revision.\n" +
                    "Press the button again within 5 seconds to confirm.");
                return;
            }

            merge._lastRevertToHeadClickTime = -10f;

            if (!merge.TryStart())
            {
                merge.LogWarning("[Reset to HEAD] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                merge._mergeCommandStarted = true;

                CancellationToken token = cts.Token;

                // Operacja ratunkowa — nie zależy od zdalnego 'svn info'.
                string opDir = ResolveOpDir(merge);

                await RunWithHeartbeatAsync(
                    merge, "update", opDir, true, token, "Reset to HEAD: Update").ConfigureAwait(false);

                await RunWithHeartbeatAsync(
                    merge, "revert --depth=infinity .", opDir, true, token, "Reset to HEAD: Revert")
                    .ConfigureAwait(false);

                await SvnRunner.RunAsync("cleanup", opDir, true, token).ConfigureAwait(false);

                merge._snapshotManager.ClearRollbackSnapshot();

                await merge.SVNManager.RefreshStatus().ConfigureAwait(false);
                await merge.RefreshResolveUI().ConfigureAwait(false);

                merge.LogSuccess("[Reset Complete] Working copy is now at HEAD.");
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[RevertToHead] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[Reset Error] {ex.Message}");
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        // =====================================================================
        // COMPARE WITH TRUNK
        // =====================================================================

        public static async Task CompareWithTrunkAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            if (!merge.TryStart())
            {
                merge.LogWarning("[Compare] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                CancellationToken token = cts.Token;

                merge.LogInfoBlock("Comparison", "Starting analysis against configured Trunk...");

                MergeContext ctx = await ResolveContextAsync(merge, token).ConfigureAwait(false);
                string trunkUrl = ctx.TrunkUrl;

                merge.LogInfo($"Trunk (z ustawień): {trunkUrl}");
                merge.LogInfo($"Current           : {ctx.CurrentUrl}");

                if (SVNMerge.Normalize(ctx.CurrentUrl) == SVNMerge.Normalize(trunkUrl))
                {
                    merge.LogWarning("Already on Trunk. Comparison skipped.");
                    return;
                }

                string incoming = await SvnRunner.RunAsync(
                    $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} --show-revs eligible",
                    ctx.OpDir,
                    false,
                    token).ConfigureAwait(false);

                string outgoing = await SvnRunner.RunAsync(
                    $"mergeinfo . {SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} --show-revs eligible",
                    ctx.OpDir,
                    false,
                    token).ConfigureAwait(false);

                if (IsSvnErrorOutput(incoming) || IsSvnErrorOutput(outgoing))
                {
                    merge.LogErrorLocal("[Comparison] mergeinfo failed; comparison unavailable.");
                    merge.LogWarning(
                        "Najczęstsza przyczyna: brak wspólnej linii historii (E195012) — " +
                        "sprawdź WC anchor oraz ścieżkę trunka w Settings > Path Settings.");
                    return;
                }

                int incomingCount = CountRevisions(incoming);
                int outgoingCount = CountRevisions(outgoing);

                merge.LogInfo("--------------------------------------");
                merge.LogInfo($"Incoming (Trunk -> Branch): {incomingCount}");
                merge.LogInfo($"Outgoing (Branch -> Trunk): {outgoingCount}");

                if (incomingCount > 0 || outgoingCount > 0)
                {
                    merge.LogWarning("DIVERGENCE DETECTED: trunk and branch are out of sync.");

                    if (incomingCount == 0)
                        merge.LogSuccess("No incoming changes. You only have local commits to push back.");
                }
                else
                {
                    merge.LogSuccess("Fully synchronized with Trunk. No merge needed.");
                }
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[CompareWithTrunk] Cancelled by user.");
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[Comparison][Paths] {ex.Message}");
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[Comparison Error] {ex.Message}");
            }
            finally
            {
                merge._mergeCts = null;
                cts?.Dispose();
                merge.End();
            }
        }

        // =====================================================================
        // FORCE SYNC FROM TRUNK  (nazwa zostaje dla UI; BEZ ignore-ancestry)
        // =====================================================================

        public static async Task ForceMergeFromTrunkAsync(
            SVNMerge merge,
            string sourceInput)
        {
            if (merge == null)
                return;

            float elapsed = Time.unscaledTime - merge._lastForceMergeClickTime;

            if (elapsed > 5f)
            {
                merge._lastForceMergeClickTime = Time.unscaledTime;
                merge.LogWarningBlock(
                    "FORCE SYNC",
                    "Ta operacja dociąga WSZYSTKIE zaległe rewizje ze skonfigurowanego trunka (lub wskazanego źródła).\n" +
                    "Ancestry NIE jest ignorowane — mergeinfo pozostaje spójne.\n" +
                    "Press the button again within 5 seconds to confirm.");
                return;
            }

            merge._lastForceMergeClickTime = -10f;

            if (merge.SVNManager == null || merge.SVNUI == null)
            {
                merge.LogErrorLocal("[Force Sync] SVN Manager or UI not initialized.");
                return;
            }

            if (!merge.TryStart())
            {
                merge.LogWarning("[Force Sync] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;
            bool snapshotSessionStarted = false;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                CancellationToken token = cts.Token;

                merge._mergeCommandStarted = false;

                await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

                MergeContext ctx = await ResolveContextAsync(merge, token).ConfigureAwait(false);

                string sourceRepoPath = string.IsNullOrWhiteSpace(sourceInput)
                    ? ctx.Paths.TrunkRepoPath
                    : await ResolveSourceRepoPathAsync(merge, ctx, sourceInput, token).ConfigureAwait(false);

                string sourceUrl = SvnLayoutResolver.BuildUrl(ctx.RepoRoot, sourceRepoPath);

                if (SVNMerge.Normalize(sourceUrl) == SVNMerge.Normalize(ctx.CurrentUrl))
                {
                    merge.LogErrorLocal("Cannot merge source into itself.");
                    return;
                }

                if (!await RepositoriesMatchAsync(ctx, sourceUrl, token).ConfigureAwait(false))
                {
                    merge.LogErrorLocal("[Force Sync] Repository UUID mismatch or unavailable.");
                    return;
                }

                if (!await EnsureAncestryAsync(
                        merge, ctx, sourceRepoPath, "Force Sync", true, token).ConfigureAwait(false))
                    return;

                merge.LogInfoBlock(
                    "FORCE SYNC",
                    $"Source: {sourceUrl}\nTarget: {ctx.CurrentUrl}\nAnchor: {ctx.OpDir}\n" +
                    "Ancestry check: ENFORCED (no --ignore-ancestry).");

                merge._hadLocalChangesBeforeMerge =
                    await merge.HasPendingMergeChanges(token).ConfigureAwait(false);

                if (merge._hadLocalChangesBeforeMerge)
                {
                    merge.LogWarning(
                        "[Force Sync] Working copy is not clean. " +
                        "Automatic rollback may include only the selected SVN revisions.");
                }

                await RunWithHeartbeatAsync(
                    merge, "update", ctx.OpDir, true, token, "Force Sync Update").ConfigureAwait(false);

                merge._snapshotManager.ClearRollbackSnapshot();
                snapshotSessionStarted = true;

                if (!await TryCaptureMergeSnapshotAsync(
                        merge, sourceUrl, ctx.CurrentUrl, ctx.OpDir, token).ConfigureAwait(false))
                {
                    merge.LogErrorLocal("[Force Sync] Aborted — could not determine merge range.");
                    return;
                }

                string args;

                if (merge._snapshotManager.HasRollbackPoint &&
                    !string.IsNullOrWhiteSpace(merge._snapshotManager.LastMergeRevisionList))
                {
                    List<long> revisions =
                        ParseStoredRevisionList(merge._snapshotManager.LastMergeRevisionList);

                    if (revisions.Count == 0)
                    {
                        merge.LogErrorLocal("[Force Sync] Stored revision list is invalid.");
                        return;
                    }

                    args = BuildCherryPickCommand(sourceUrl, revisions);
                    merge.LogInfo($"[Force Sync] Revisions: {string.Join(",", revisions)}");
                }
                else
                {
                    args =
                        $"merge {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                        "--non-interactive --accept postpone";
                }

                merge._mergeCommandStarted = true;

                string output = await RunWithHeartbeatAsync(
                    merge, args, ctx.OpDir, true, token, "Force Sync").ConfigureAwait(false);

                await ProcessMergeResultAsync(merge, output, false, token).ConfigureAwait(false);

                await merge.SVNManager.RefreshStatus().ConfigureAwait(false);
                await merge.RefreshResolveUI().ConfigureAwait(false);

                merge.LogWarning("Please commit this merge immediately to record the history.");
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[Force Sync] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);

                if (snapshotSessionStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[Force Sync][Paths] {ex.Message}");

                if (snapshotSessionStarted && !merge._mergeCommandStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[Force Sync Error] {ex.Message}");

                if (snapshotSessionStarted && !merge._mergeCommandStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        // =====================================================================
        // REPAIR MERGE HISTORY (record-only, BEZ ignore-ancestry)
        // =====================================================================

        public static async Task RepairMergeHistoryAsync(SVNMerge merge)
        {
            if (merge == null)
                return;

            float elapsed = Time.unscaledTime - merge._lastRepairMergeClickTime;

            if (elapsed > 5f)
            {
                merge._lastRepairMergeClickTime = Time.unscaledTime;
                merge.LogWarningBlock(
                    "REPAIR MERGE HISTORY",
                    "This operation modifies svn:mergeinfo metadata.\n" +
                    "No files will be changed, but repository history will be altered.\n" +
                    "Press the button again within 5 seconds to confirm.");
                return;
            }

            merge._lastRepairMergeClickTime = -10f;

            if (merge.SVNManager == null || merge.SVNUI == null)
            {
                merge.LogErrorLocal("[RepairMergeHistory] SVN Manager or UI not initialized.");
                return;
            }

            if (!merge.TryStart())
            {
                merge.LogWarning("[RepairMergeHistory] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                CancellationToken token = cts.Token;

                await merge.SVNManager.CancelBackgroundTasksAsync().ConfigureAwait(false);
                await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

                MergeContext ctx = await ResolveContextAsync(merge, token).ConfigureAwait(false);

                if (SVNMerge.Normalize(ctx.CurrentUrl) != SVNMerge.Normalize(ctx.TrunkUrl))
                {
                    merge.LogErrorLocal(
                        "[RepairMergeHistory] This operation must be performed on configured trunk.");
                    merge.LogWarning($"Trunk (ustawienia): {ctx.TrunkUrl}");
                    merge.LogWarning($"Current           : {ctx.CurrentUrl}");
                    merge.LogWarning("Przełącz się na trunk (lub popraw ścieżkę trunka w Settings).");
                    return;
                }

                merge._snapshotManager.LoadFromFile();

                string sourceUrl = null;
                string sourceRepoPath = null;

                if (merge._snapshotManager.HasRollbackPoint &&
                    !string.IsNullOrWhiteSpace(merge._snapshotManager.LastMergeSource))
                {
                    sourceUrl = merge._snapshotManager.LastMergeSource;
                    sourceRepoPath = RepoPathFromUrl(sourceUrl, ctx.RepoRoot);
                }
                else
                {
                    sourceUrl = await DetermineSourceBranchFromLogAsync(
                        merge, ctx.RepoRoot, ctx.OpDir, token).ConfigureAwait(false);

                    sourceRepoPath = RepoPathFromUrl(sourceUrl, ctx.RepoRoot);
                }

                if (string.IsNullOrWhiteSpace(sourceUrl))
                {
                    merge.LogErrorLocal("[RepairMergeHistory] Could not determine source branch.");
                    return;
                }

                if (!await RepositoriesMatchAsync(ctx, sourceUrl, token).ConfigureAwait(false))
                {
                    merge.LogErrorLocal("[RepairMergeHistory] Repository UUID mismatch or unavailable.");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(sourceRepoPath) &&
                    !await EnsureAncestryAsync(
                        merge, ctx, sourceRepoPath, "RepairMergeHistory", true, token).ConfigureAwait(false))
                    return;

                if (await merge.HasPendingMergeChanges(token).ConfigureAwait(false))
                {
                    merge.LogWarning(
                        "[RepairMergeHistory] Working copy has pending changes. " +
                        "Review them before committing the mergeinfo change.");
                }

                // Bez --ignore-ancestry: jeśli SVN odmówi, to sygnał że ścieżka jest zła.
                string args =
                    $"merge --record-only " +
                    $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                    "--non-interactive --accept postpone";

                merge._mergeCommandStarted = true;

                string output;

                try
                {
                    output = await SvnRunner.RunAsync(args, ctx.OpDir, true, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsAncestryError(ex))
                {
                    LogAncestryFailure(merge, "RepairMergeHistory", ex);
                    return;
                }

                if (IsSvnErrorOutput(output))
                {
                    merge.LogErrorLocal($"[RepairMergeHistory] SVN error: {output.Trim()}");
                    return;
                }

                merge.LogSuccess("[RepairMergeHistory] Mergeinfo successfully recorded.");
                merge.LogWarning("Please review and commit this change.");

                await merge.SVNManager.RefreshStatus().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[RepairMergeHistory] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[RepairMergeHistory][Paths] {ex.Message}");
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[RepairMergeHistory Error] {ex.Message}");
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        // =====================================================================
        // CHERRY-PICK
        // =====================================================================

        public static async Task CherryPickMergeAsync(
            SVNMerge merge,
            string sourceInput,
            string revisionInput,
            bool isDryRun)
        {
            if (merge == null)
                return;

            if (merge.SVNManager == null || merge.SVNUI == null)
            {
                merge.LogErrorLocal("[Error] SVN Manager or UI not initialized.");
                return;
            }

            if (!merge.TryStart())
            {
                merge.LogWarning("[Cherry-pick] Another operation is already in progress.");
                return;
            }

            CancellationTokenSource cts = null;
            bool snapshotSessionStarted = false;

            try
            {
                cts = new CancellationTokenSource();
                merge._mergeCts = cts;
                CancellationToken token = cts.Token;

                merge._mergeCommandStarted = false;
                merge._hadLocalChangesBeforeMerge = false;

                if (string.IsNullOrWhiteSpace(revisionInput))
                {
                    merge.LogErrorLocal("[Cherry-pick] No revision specified.");
                    return;
                }

                var revisionItems = SvnRevisionRangeParser.Parse(revisionInput);

                if (revisionItems == null || revisionItems.Count == 0)
                {
                    merge.LogErrorLocal("[Cherry-pick] No valid revisions specified.");
                    return;
                }

                List<long> revisions = ExpandRevisionItems(revisionItems);

                if (revisions.Count == 0)
                {
                    merge.LogErrorLocal("[Cherry-pick] No valid revisions specified.");
                    return;
                }

                await merge.EnsureWcRootAsync(token).ConfigureAwait(false);

                MergeContext ctx = await ResolveContextAsync(merge, token).ConfigureAwait(false);

                string sourceRepoPath =
                    await ResolveSourceRepoPathAsync(merge, ctx, sourceInput, token).ConfigureAwait(false);

                string sourceUrl = SvnLayoutResolver.BuildUrl(ctx.RepoRoot, sourceRepoPath);

                if (SVNMerge.Normalize(sourceUrl) == SVNMerge.Normalize(ctx.CurrentUrl))
                {
                    merge.LogErrorLocal("Cannot cherry-pick from the same branch into itself.");
                    return;
                }

                if (!await RepositoriesMatchAsync(ctx, sourceUrl, token).ConfigureAwait(false))
                {
                    merge.LogErrorLocal("Repository UUID mismatch or unavailable.");
                    return;
                }

                if (await merge.HasPendingMergeChanges(token).ConfigureAwait(false))
                {
                    merge.LogWarningBlock(
                        "MERGE BLOCKED",
                        "Working copy contains uncommitted changes.\n" +
                        "Commit, revert or cleanup before cherry-picking.");
                    return;
                }

                if (!await EnsureAncestryAsync(
                        merge, ctx, sourceRepoPath, "Cherry-pick", !isDryRun, token).ConfigureAwait(false))
                    return;

                string revisionDescription = string.Join(", ", revisions.Select(r => r.ToString()));

                merge.LogInfoBlock(
                    "CHERRY-PICK SESSION START",
                    $"Source: {sourceUrl}\n" +
                    $"Target: {ctx.CurrentUrl}\n" +
                    $"Anchor: {ctx.OpDir}\n" +
                    $"Revisions: {revisionDescription}\n" +
                    $"Mode: {(isDryRun ? "DRY RUN" : "LIVE")}");

                await RunWithHeartbeatAsync(
                    merge, "update", ctx.OpDir, true, token, "Cherry-Pick Update").ConfigureAwait(false);

                if (!isDryRun)
                {
                    merge._snapshotManager.ClearRollbackSnapshot();
                    snapshotSessionStarted = true;

                    if (revisions.Count <= MaxUndoListRevisions)
                    {
                        merge._snapshotManager.SetSnapshot(
                            sourceUrl,
                            (revisions[0] - 1).ToString(),
                            revisions[revisions.Count - 1].ToString(),
                            string.Join(",", revisions),
                            ctx.CurrentUrl);

                        merge._snapshotManager.SaveRollbackSnapshot();

                        merge.LogInfoBlock(
                            "CHERRY-PICK SNAPSHOT",
                            $"Created rollback point for {revisionDescription}.");
                    }
                    else
                    {
                        merge.LogWarningBlock(
                            "CHERRY-PICK SNAPSHOT UNAVAILABLE",
                            $"Revision selection exceeds {MaxUndoListRevisions} revisions.\n" +
                            "Automatic Undo will not be available.");
                    }
                }

                // -c zamiast -r: svn log przyjmuje listę rewizji po -c.
                string logArgs =
                    $"log -c {string.Join(",", revisions)} -v --xml " +
                    $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} --non-interactive";

                string logXml = await SvnRunner.RunAsync(
                    logArgs, ctx.OpDir, false, token).ConfigureAwait(false);

                SVNMerge.MergeFileResult previewResult =
                    ParseCherryPickLogXml(
                        logXml,
                        ComputeSourcePathPrefix(sourceUrl, ctx.RepoRoot),
                        out string commitMessage);

                if (previewResult.Files.Count > 0)
                {
                    merge.LogInfoBlock(
                        "REVISION CONTENTS",
                        $"Commit msg: {commitMessage}\nFiles affected: {previewResult.Files.Count}");

                    if (isDryRun)
                        merge.RaiseDryRunCompleted(previewResult);
                }

                string args = BuildCherryPickCommand(sourceUrl, revisions, isDryRun);

                if (!isDryRun)
                    merge._mergeCommandStarted = true;

                string output;

                try
                {
                    output = await RunWithHeartbeatAsync(
                        merge,
                        args,
                        ctx.OpDir,
                        !isDryRun,
                        token,
                        "Cherry-Pick Merge").ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (IsAncestryError(ex))
                {
                    LogAncestryFailure(merge, "Cherry-pick", ex);
                    throw;
                }

                await ProcessMergeResultAsync(merge, output, isDryRun, token).ConfigureAwait(false);

                if (!isDryRun)
                {
                    await merge.SVNManager.RefreshStatus().ConfigureAwait(false);
                    await merge.RefreshResolveUI().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning("[Cherry-pick] Cancelled by user.");
                await merge.SafeCleanupAfterCancel().ConfigureAwait(false);

                if (snapshotSessionStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            catch (SvnPathException ex)
            {
                merge.LogErrorLocal($"[Cherry-pick][Paths] {ex.Message}");

                if (snapshotSessionStarted && !merge._mergeCommandStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[Cherry-pick Error] {ex.Message}");

                if (snapshotSessionStarted && !merge._mergeCommandStarted)
                    merge._snapshotManager.ClearRollbackSnapshot();
            }
            finally
            {
                merge._hadLocalChangesBeforeMerge = false;
                merge._mergeCommandStarted = false;
                merge._mergeCts = null;

                cts?.Dispose();
                merge.End();
            }
        }

        // =====================================================================
        // CORE HELPERS
        // =====================================================================

        private static async Task<bool> CheckMergeEligibilityAsync(
            SVNMerge merge,
            MergeContext ctx,
            string sourceUrl,
            bool sourceIsTrunk,
            bool currentIsTrunk,
            CancellationToken token)
        {
            string trunkUrl = ctx.TrunkUrl;

            if (!sourceIsTrunk && currentIsTrunk)
            {
                merge.LogInfo("[Merge] Reintegrate detected. Checking synchronization...");

                string eligible = await RunWithHeartbeatAsync(
                    merge,
                    $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} " +
                    $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} --show-revs eligible",
                    ctx.OpDir,
                    false,
                    token,
                    "Checking Reintegrate Sync").ConfigureAwait(false);

                if (IsSvnErrorOutput(eligible))
                {
                    merge.LogErrorLocal("[Merge] Reintegrate sync check failed; aborting.");
                    return false;
                }

                int missing = CountRevisions(eligible);

                if (missing > 0)
                {
                    merge.LogErrorLocal(
                        $"Branch is not synchronized with trunk. Missing {missing} revisions.");
                    return false;
                }
            }

            if (sourceIsTrunk && !currentIsTrunk)
            {
                string eligible = await RunWithHeartbeatAsync(
                    merge,
                    $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} . --show-revs eligible",
                    ctx.OpDir,
                    false,
                    token,
                    "Checking Sync Merge").ConfigureAwait(false);

                if (IsSvnErrorOutput(eligible))
                {
                    merge.LogErrorLocal("[Merge] Sync check failed; aborting.");
                    return false;
                }

                if (CountRevisions(eligible) == 0)
                {
                    merge.LogInfoBlock(
                        "Merge Blocked",
                        "Branch is already fully synchronized with Trunk.");
                    return false;
                }
            }

            return true;
        }

        private static async Task<bool> TryCaptureMergeSnapshotAsync(
            SVNMerge merge,
            string sourceUrl,
            string workingCopyUrl,
            string opDir,
            CancellationToken token)
        {
            string eligible = await SvnRunner.RunAsync(
                $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} . --show-revs eligible",
                opDir,
                true,
                token).ConfigureAwait(false);

            if (IsSvnErrorOutput(eligible))
            {
                merge.LogErrorLocal($"[Snapshot] Mergeinfo failed: {eligible.Trim()}");
                return false;
            }

            List<long> revisions = ParseRevisionList(eligible);

            if (revisions.Count == 0)
            {
                merge.LogInfo("[Snapshot] No eligible revisions; no rollback point created.");
                return true;
            }

            long firstPeg = revisions[0] - 1;
            long lastEligible = revisions[revisions.Count - 1];

            merge._snapshotManager.SetSnapshot(
                sourceUrl,
                firstPeg.ToString(),
                lastEligible.ToString(),
                string.Join(",", revisions),
                workingCopyUrl);

            merge._snapshotManager.SaveRollbackSnapshot();

            merge.LogInfoBlock(
                "MERGE SNAPSHOT CREATED",
                $"Eligible: r{revisions[0]} → r{lastEligible}\n" +
                "(Undo will reverse exactly these revisions)");

            return true;
        }

        private static async Task<string> ExecuteMergeCommandAsync(
            SVNMerge merge,
            string sourceUrl,
            bool isDryRun,
            string opDir,
            CancellationToken token)
        {
            if (!isDryRun)
                merge._mergeCommandStarted = true;

            string dryRunFlag = isDryRun ? "--dry-run " : string.Empty;

            string args =
                $"merge {dryRunFlag}" +
                $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                "--non-interactive --accept postpone";

            try
            {
                return await RunWithHeartbeatAsync(
                    merge,
                    args,
                    opDir,
                    !isDryRun,
                    token,
                    isDryRun ? "Dry-Run Merge" : "Live Merge").ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsAncestryError(ex))
            {
                LogAncestryFailure(merge, "Merge", ex);
                throw;
            }
        }

        private static Task ProcessMergeResultAsync(
            SVNMerge merge,
            string output,
            bool isDryRun,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (IsSvnErrorOutput(output))
            {
                merge.LogErrorLocal($"[Merge] SVN reported an error: {output.Trim()}");
                return Task.CompletedTask;
            }

            SVNMerge.MergeFileResult result =
                SvnMergeOutputParser.Parse(output) ?? new SVNMerge.MergeFileResult();

            result.Files ??= new List<SVNMerge.MergeFileInfo>();
            result.SkippedPaths ??= new List<string>();

            if (result.Files.Count == 0 && result.Conflicts == 0 && !result.MergeInfoUpdated)
            {
                merge.LogSuccess("Everything is already up to date.");

                if (isDryRun)
                    merge.RaiseDryRunCompleted(result);

                return Task.CompletedTask;
            }

            string summary =
                $"Changes: {result.RealChanges}, Conflicts: {result.Conflicts}, Skipped: {result.Skipped}";

            if (result.MergeInfoUpdated)
                summary += ", MergeInfo updated";

            if (result.HasTreeConflicts)
                summary += ", TREE CONFLICTS";

            if (isDryRun)
            {
                merge.LogInfoBlock("DRY RUN RESULT", summary);
                merge.RaiseDryRunCompleted(result);
            }
            else if (result.Conflicts > 0)
            {
                merge.LogErrorLocal("[MERGE COMPLETED WITH CONFLICTS] " + summary);
            }
            else
            {
                merge.LogSuccessBlock("MERGE COMPLETED", summary);
            }

            return Task.CompletedTask;
        }

        private static string BuildCherryPickCommand(
            string sourceUrl,
            IReadOnlyList<long> revisions,
            bool dryRun = false)
        {
            string revisionArgs = $"-c {string.Join(",", revisions)}";

            string flags =
                $"{(dryRun ? "--dry-run " : string.Empty)}" +
                "--non-interactive --accept postpone";

            return $"merge {revisionArgs} {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} {flags}";
        }

        private static string BuildReverseRevisionCommand(
            IReadOnlyList<long> revisions,
            string sourceUrl)
        {
            string revisionArgs =
                $"-c {string.Join(",", revisions.Select(revision => $"-{revision}"))}";

            return
                $"merge {revisionArgs} {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                "--non-interactive --accept postpone";
        }

        private static string RepoPathFromUrl(string url, string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(repoRoot))
                return null;

            string root = repoRoot.Trim().TrimEnd('/');
            string trimmed = url.Trim().TrimEnd('/');

            if (trimmed.Equals(root, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            if (trimmed.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return trimmed.Substring(root.Length + 1);

            return null;
        }

        // =====================================================================
        // REVISION PARSING / REFLECTION
        // =====================================================================

        private static List<long> ExpandRevisionItems<T>(IEnumerable<T> items)
        {
            List<long> revisions = new List<long>();

            if (items == null)
                return revisions;

            foreach (T item in items)
            {
                if (item == null)
                    return new List<long>();

                if (item is long longValue)
                {
                    if (longValue <= 0)
                        return new List<long>();

                    revisions.Add(longValue);

                    if (revisions.Count > MaxUndoListRevisions)
                        return new List<long>();

                    continue;
                }

                if (item is int intValue)
                {
                    if (intValue <= 0)
                        return new List<long>();

                    revisions.Add(intValue);

                    if (revisions.Count > MaxUndoListRevisions)
                        return new List<long>();

                    continue;
                }

                if (item is string textValue)
                {
                    string trimmed = textValue.Trim();

                    if (trimmed.Length == 0)
                        return new List<long>();

                    int separator = trimmed.IndexOf('-');

                    if (separator < 0)
                        separator = trimmed.IndexOf(':');

                    if (separator >= 0)
                    {
                        if (!long.TryParse(trimmed.Substring(0, separator).Trim(), out long rangeStart) ||
                            !long.TryParse(trimmed.Substring(separator + 1).Trim(), out long rangeEnd))
                        {
                            return new List<long>();
                        }

                        if (rangeStart <= 0 || rangeEnd < rangeStart)
                            return new List<long>();

                        if (rangeEnd - rangeStart > MaxUndoListRevisions)
                            return new List<long>();

                        for (long revision = rangeStart; revision <= rangeEnd; revision++)
                        {
                            revisions.Add(revision);

                            if (revisions.Count > MaxUndoListRevisions)
                                return new List<long>();
                        }
                    }
                    else
                    {
                        if (!long.TryParse(trimmed, out long single) || single <= 0)
                            return new List<long>();

                        revisions.Add(single);

                        if (revisions.Count > MaxUndoListRevisions)
                            return new List<long>();
                    }

                    continue;
                }

                if (!TryGetLongMember(item, new[] { "Start", "StartRevision", "From", "Item1", "Revision" }, out long start))
                    return new List<long>();

                if (start <= 0)
                    return new List<long>();

                bool hasEnd = TryGetLongMember(item, new[] { "End", "EndRevision", "To", "Item2" }, out long end);
                bool isRange = false;

                if (TryGetBoolMember(item, new[] { "IsRange" }, out bool rangeFlag))
                    isRange = rangeFlag;

                if (hasEnd && end != start)
                    isRange = true;

                if (isRange)
                {
                    if (!hasEnd)
                        return new List<long>();

                    if (end < start)
                        return new List<long>();

                    if (end - start > MaxUndoListRevisions)
                        return new List<long>();

                    for (long revision = start; revision <= end; revision++)
                    {
                        revisions.Add(revision);

                        if (revisions.Count > MaxUndoListRevisions)
                            return new List<long>();
                    }
                }
                else
                {
                    revisions.Add(start);

                    if (revisions.Count > MaxUndoListRevisions)
                        return new List<long>();
                }
            }

            return revisions.Distinct().OrderBy(revision => revision).ToList();
        }

        private static bool TryGetLongMember(object obj, string[] names, out long value)
        {
            value = 0;

            if (obj == null)
                return false;

            Type type = obj.GetType();

            foreach (string name in names)
            {
                PropertyInfo property = type.GetProperty(name);

                if (property != null && property.CanRead)
                {
                    object raw = property.GetValue(obj, null);

                    if (raw != null)
                    {
                        try
                        {
                            value = Convert.ToInt64(raw);
                            return true;
                        }
                        catch
                        {
                            return false;
                        }
                    }
                }

                FieldInfo field = type.GetField(name);

                if (field != null)
                {
                    object raw = field.GetValue(obj);

                    if (raw != null)
                    {
                        try
                        {
                            value = Convert.ToInt64(raw);
                            return true;
                        }
                        catch
                        {
                            return false;
                        }
                    }
                }
            }

            return false;
        }

        private static bool TryGetBoolMember(object obj, string[] names, out bool value)
        {
            value = false;

            if (obj == null)
                return false;

            Type type = obj.GetType();

            foreach (string name in names)
            {
                PropertyInfo property = type.GetProperty(name);

                if (property != null && property.CanRead)
                {
                    object raw = property.GetValue(obj, null);

                    if (raw is bool boolValue)
                    {
                        value = boolValue;
                        return true;
                    }
                }

                FieldInfo field = type.GetField(name);

                if (field != null)
                {
                    object raw = field.GetValue(obj);

                    if (raw is bool boolFieldValue)
                    {
                        value = boolFieldValue;
                        return true;
                    }
                }
            }

            return false;
        }

        private static SVNMerge.MergeFileResult ParseCherryPickLogXml(
            string xmlOutput,
            string sourcePathPrefix,
            out string message)
        {
            SVNMerge.MergeFileResult result = new SVNMerge.MergeFileResult();
            message = "N/A";

            if (string.IsNullOrWhiteSpace(xmlOutput))
                return result;

            string prefix = (sourcePathPrefix ?? string.Empty).Trim().TrimEnd('/');

            try
            {
                XmlDocument document = new XmlDocument();
                document.LoadXml(xmlOutput);

                XmlNodeList logEntries = document.SelectNodes("descendant::logentry");

                if (logEntries == null)
                    return result;

                List<string> messages = new List<string>();
                HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (XmlNode logEntry in logEntries)
                {
                    string entryMessage = logEntry.SelectSingleNode("msg")?.InnerText?.Trim();

                    if (!string.IsNullOrWhiteSpace(entryMessage))
                        messages.Add(entryMessage);

                    XmlNodeList pathNodes = logEntry.SelectNodes("descendant::path");

                    if (pathNodes == null)
                        continue;

                    foreach (XmlNode pathNode in pathNodes)
                    {
                        string action = pathNode.Attributes?["action"]?.Value ?? "M";
                        string filePath = pathNode.InnerText?.Trim() ?? string.Empty;

                        if (filePath.Length == 0)
                            continue;

                        if (prefix.Length > 0)
                        {
                            if (filePath.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                            {
                                filePath = ". (Root / Property Change)";
                            }
                            else if (filePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                            {
                                filePath = filePath.Substring(prefix.Length + 1);
                            }
                        }

                        string key = $"{action}:{filePath}";

                        if (!seenPaths.Add(key))
                            continue;

                        result.Files.Add(
                            new SVNMerge.MergeFileInfo
                            {
                                Path = filePath,
                                State = char.ToUpperInvariant(action[0])
                            });
                    }
                }

                message = messages.Count > 0
                    ? string.Join(" | ", messages)
                    : "No commit message provided.";

                result.RealChanges = result.Files.Count;
                result.Added = result.Files.Count(file => file.State == 'A');
                result.Updated = result.Files.Count(file => file.State == 'M' || file.State == 'R');
                result.Deleted = result.Files.Count(file => file.State == 'D');
            }
            catch (XmlException)
            {
            }

            return result;
        }

        private static async Task<bool> RepositoriesMatchAsync(
            MergeContext ctx,
            string sourceUrl,
            CancellationToken token)
        {
            string currentUuid = ctx.Wc?.Uuid;

            if (string.IsNullOrWhiteSpace(currentUuid))
            {
                currentUuid = (await SvnRunner.RunAsync(
                        "info --show-item repos-uuid",
                        ctx.OpDir,
                        false,
                        token).ConfigureAwait(false))?.Trim();
            }

            string sourceUuid = (await SvnRunner.RunAsync(
                    $"info {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} --show-item repos-uuid",
                    ctx.OpDir,
                    false,
                    token).ConfigureAwait(false))?.Trim();

            return !string.IsNullOrWhiteSpace(currentUuid) &&
                   !string.IsNullOrWhiteSpace(sourceUuid) &&
                   string.Equals(currentUuid, sourceUuid, StringComparison.Ordinal);
        }

        // =====================================================================
        // HEARTBEAT
        // =====================================================================

        private static async Task<string> RunWithHeartbeatAsync(
            SVNMerge merge,
            string command,
            string workingDirectory,
            bool logErrors,
            CancellationToken token,
            string context)
        {
            using (CancellationTokenSource heartbeatCts =
                   CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Task heartbeatTask = RunHeartbeatLoopAsync(merge, heartbeatCts.Token, context);

                try
                {
                    return await SvnRunner.RunAsync(command, workingDirectory, logErrors, token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    heartbeatCts.Cancel();

                    try
                    {
                        await heartbeatTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }

        private static async Task RunHeartbeatLoopAsync(
            SVNMerge merge,
            CancellationToken token,
            string context)
        {
            int elapsedSeconds = 0;

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(15000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                elapsedSeconds += 15;
                merge.LogInfo($"[{context}] Still working... ({elapsedSeconds}s elapsed)");
            }
        }

        // =====================================================================
        // PARSERS / CLASSIFIERS
        // =====================================================================

        private static List<long> ParseRevisionList(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new List<long>();

            return raw
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("r", StringComparison.OrdinalIgnoreCase))
                .Select(line => line.Substring(1))
                .Select(line => long.TryParse(line, out long revision) ? revision : -1)
                .Where(revision => revision > 0)
                .Distinct()
                .OrderBy(revision => revision)
                .ToList();
        }

        private static List<long> ParseStoredRevisionList(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new List<long>();

            List<long> revisions = new List<long>();

            foreach (string item in raw.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!long.TryParse(item.Trim(), out long revision) || revision <= 0)
                    return new List<long>();

                revisions.Add(revision);

                if (revisions.Count > MaxUndoListRevisions)
                    return new List<long>();
            }

            return revisions.Distinct().OrderBy(revision => revision).ToList();
        }

        private static string ComputeSourcePathPrefix(string sourceUrl, string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(sourceUrl))
                return null;

            string url = sourceUrl.Trim().TrimEnd('/');
            string root = (repoRoot ?? string.Empty).Trim().TrimEnd('/');

            if (root.Length > 0 && url.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return url.Substring(root.Length);

            return null;
        }

        private static bool IsSvnErrorOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;

            string trimmed = output.TrimStart();

            return trimmed.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("svn: W", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAncestryError(Exception exception)
        {
            string message = exception?.Message ?? string.Empty;

            return message.IndexOf("ancestry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("reintegrate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195016", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195012", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195014", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsMixedRevisionError(Exception exception)
        {
            string message = exception?.Message ?? string.Empty;

            return message.IndexOf("mixed-revision", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195020", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsTreeConflictError(Exception exception)
        {
            string message = exception?.Message ?? string.Empty;

            return message.IndexOf("E155035", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("Attempt to add tree conflict", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int CountRevisions(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return 0;

            return output
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Count(line => line.TrimStart().StartsWith("r", StringComparison.OrdinalIgnoreCase));
        }

        private static async Task<string> DetermineSourceBranchFromLogAsync(
            SVNMerge merge,
            string repoRoot,
            string opDir,
            CancellationToken token)
        {
            try
            {
                string logOutput = await SvnRunner.RunAsync(
                    "log --stop-on-copy --xml --verbose -l 20",
                    opDir,
                    true,
                    token).ConfigureAwait(false);

                long revision = FindIncompleteReintegrateRevisionInXml(logOutput);

                if (revision <= 0)
                    return null;

                string diffOutput = await SvnRunner.RunAsync(
                    $"diff -c {revision} --properties-only",
                    opDir,
                    false,
                    token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(diffOutput))
                    return null;

                foreach (string line in diffOutput.Split(
                             new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();

                    if (!trimmed.StartsWith("+", StringComparison.Ordinal) ||
                        (!trimmed.Contains("/branches/") && !trimmed.Contains("/tags/")))
                    {
                        continue;
                    }

                    string candidate = trimmed.Substring(1).Trim();

                    int lastSlash = candidate.LastIndexOf('/');
                    int colonIndex = lastSlash >= 0
                        ? candidate.IndexOf(':', lastSlash)
                        : candidate.IndexOf(':');

                    if (colonIndex > 0)
                        candidate = candidate.Substring(0, colonIndex);

                    if (candidate.StartsWith("/", StringComparison.Ordinal))
                        candidate = $"{repoRoot.TrimEnd('/')}{candidate}";

                    if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri uri) &&
                        IsSupportedSvnScheme(uri.Scheme))
                    {
                        return candidate;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                merge.LogWarning($"[RepairMergeHistory] Heuristic failed: {ex.Message}");
            }

            return null;
        }

        private static long FindIncompleteReintegrateRevisionInXml(string xmlOutput)
        {
            if (string.IsNullOrWhiteSpace(xmlOutput))
                return -1;

            try
            {
                XmlDocument document = new XmlDocument();
                document.LoadXml(xmlOutput);

                XmlNodeList entries = document.SelectNodes("descendant::logentry");

                if (entries == null)
                    return -1;

                foreach (XmlNode entry in entries)
                {
                    if (!long.TryParse(entry.Attributes?["revision"]?.Value, out long revision))
                        continue;

                    XmlNodeList paths = entry.SelectNodes("descendant::path");

                    if (paths == null)
                        continue;

                    foreach (XmlNode path in paths)
                    {
                        string pathText = path.InnerText?.Trim();
                        string propMods = path.Attributes?["prop-mods"]?.Value;

                        if ((pathText == "." || string.IsNullOrEmpty(pathText)) &&
                            string.Equals(propMods, "true", StringComparison.OrdinalIgnoreCase))
                        {
                            string message = entry.SelectSingleNode("msg")?.InnerText ?? string.Empty;

                            if (message.IndexOf("reintegrate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                message.IndexOf("merge", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                return revision;
                            }
                        }
                    }
                }
            }
            catch (XmlException)
            {
                return -1;
            }

            return -1;
        }

        private static bool IsSupportedSvnScheme(string scheme)
        {
            return scheme == Uri.UriSchemeHttp ||
                   scheme == Uri.UriSchemeHttps ||
                   scheme == "svn" ||
                   scheme == "svn+ssh" ||
                   scheme == "file";
        }
    }
}