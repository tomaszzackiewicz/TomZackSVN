using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SVN.Core
{
    public sealed class SvnSwitchPlan
    {
        public bool Ok;
        public string Message = "";
        public string TargetUrl;
        public string TargetRepoPath;
        public string OpDir;
        public string CurrentUrl;
        public string CurrentLabel;
        public bool HasLocalChanges;
        public string ShelfName;
        public SvnAncestryReport Report;

        // Staleness guards: ExecuteSwitchAsync revalidates all of these
        // against the live working copy before it touches anything.
        public string WorkingDir;
        public string RepoRoot;
        public string CurrentRepoPath;
        public string TargetName;
        public bool IsTag;
        public DateTime PreparedUtc;
    }

    public static class SvnSwitchOperations
    {
        // Reflection resolved once. Public API is preferred when available.
        private static readonly MethodInfo BarSetIdleMethod =
            typeof(SVNBar).GetMethod("SetIdle", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

        private static readonly PropertyInfo BarStateProperty =
            typeof(SVNBar).GetProperty("State", BindingFlags.Public | BindingFlags.Instance);

        private static readonly FieldInfo BarStateField =
            typeof(SVNBar).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly StringComparison PathComparison =
            Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        private static readonly TimeSpan PlanFreshness = TimeSpan.FromMinutes(2);

        public static async Task<SvnSwitchPlan> PrepareSwitchAsync(
            SVNManager manager,
            string targetName,
            bool isTag,
            CancellationToken token)
        {
            var plan = new SvnSwitchPlan
            {
                TargetName = targetName?.Trim(),
                IsTag = isTag,
                PreparedUtc = DateTime.UtcNow
            };

            try
            {
                token.ThrowIfCancellationRequested();

                if (manager == null || string.IsNullOrWhiteSpace(manager.WorkingDir))
                {
                    plan.Message = "Load a project first (WorkingDir is empty).";
                    return plan;
                }

                if (string.IsNullOrWhiteSpace(targetName))
                {
                    plan.Message = "No branch/tag selected.";
                    return plan;
                }

                // Capture once: every await below must still belong to
                // this project, otherwise the plan describes the old
                // project's working copy.
                string workingDir = manager.WorkingDir.Trim();
                plan.WorkingDir = workingDir;

                SvnPathSettings paths = await SvnPathSettings
                    .LoadForAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    plan.Message = "Project changed while preparing the switch. Prepare it again.";
                    return plan;
                }

                if (paths == null)
                {
                    plan.Message = "Failed to load path settings for the working directory.";
                    return plan;
                }

                // Async auto-anchor: empty/stale anchor must never leave
                // plan.OpDir pointing at the container WorkingDir.
                string opDir = await paths
                    .ResolveOperationDirAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    plan.Message = "Project changed while preparing the switch. Prepare it again.";
                    return plan;
                }

                if (string.IsNullOrWhiteSpace(opDir) || !Directory.Exists(opDir))
                {
                    plan.Message = $"Operation directory is not available: '{opDir}'. Check Settings > Path Settings.";
                    return plan;
                }

                opDir = opDir.Trim();

                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    plan.Message = "Project changed while preparing the switch. Prepare it again.";
                    return plan;
                }

                if (wc == null)
                {
                    plan.Message = $"Could not read SVN working-copy info from '{opDir}'.";
                    return plan;
                }

                if (wc.IsContainerCheckout(paths))
                {
                    plan.Message =
                        $"Operation directory is still a container checkout: '{wc.RelativeUrl}' ({opDir}). " +
                        "Auto-anchor did not resolve a branch root.";
                    return plan;
                }

                if (IsDescendantOfTrunk(wc.RepoPath, paths))
                {
                    plan.Message =
                        $"Operation directory is a subfolder of trunk: '{wc.RelativeUrl}' ({opDir}), " +
                        "not an operation root.";
                    return plan;
                }

                // Working copy is the source of truth for repo root.
                string repoRoot = NormalizeRepoRoot(
                    string.IsNullOrWhiteSpace(wc.RepoRoot)
                        ? paths.RepoRootUrl
                        : wc.RepoRoot);

                if (repoRoot == null)
                {
                    plan.Message = "Repository root URL is unknown. Set it in Settings > Path Settings (Detect).";
                    return plan;
                }

                paths.RepoRootUrl = repoRoot;
                plan.OpDir = opDir;
                plan.RepoRoot = repoRoot;
                plan.CurrentUrl = wc.Url?.Trim().TrimEnd('/');
                plan.CurrentRepoPath = wc.RepoPath;
                plan.CurrentLabel = wc.BranchLabel(paths);

                string repoPath = await ResolveSwitchTargetAsync(
                    opDir, paths, repoRoot, plan.TargetName, isTag, token)
                    .ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    plan.Message = "Project changed while preparing the switch. Prepare it again.";
                    return plan;
                }

                string targetUrl = SvnLayoutResolver.BuildUrl(repoRoot, repoPath);

                plan.TargetRepoPath = repoPath;
                plan.TargetUrl = targetUrl;

                token.ThrowIfCancellationRequested();

                if (string.Equals(
                        SVNMerge.Normalize(targetUrl),
                        SVNMerge.Normalize(wc.Url),
                        StringComparison.Ordinal))
                {
                    plan.Message = $"Already on '{plan.TargetName}'.";
                    return plan;
                }

                plan.Report = await SvnAncestryGate.ValidateAsync(
                    opDir, paths, repoPath, token).ConfigureAwait(false);

                plan.HasLocalChanges = await HasLocalModificationsAsync(opDir, token)
                    .ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    plan.Ok = false;
                    plan.Message = "Project changed while preparing the switch. Prepare it again.";
                    return plan;
                }

                if (plan.Report == null)
                {
                    plan.Message = "Ancestry validation returned no report.";
                    return plan;
                }

                plan.Ok = plan.Report.Ok;
                plan.PreparedUtc = DateTime.UtcNow;
                plan.Message = plan.Ok
                    ? "OK"
                    : (plan.Report.Errors != null && plan.Report.Errors.Count > 0
                        ? string.Join("\n", plan.Report.Errors)
                        : "Ancestry validation failed (no details available).");

                return plan;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SvnPathException ex)
            {
                plan.Ok = false;
                plan.Message = ex.Message;
                return plan;
            }
            catch (Exception ex)
            {
                plan.Ok = false;
                plan.Message = $"Unexpected error while preparing switch: {ex.Message}";
                return plan;
            }
        }

        public static async Task<bool> ExecuteSwitchAsync(
            SVNManager manager,
            SvnSwitchPlan plan,
            CancellationToken token,
            Action<string> log,
            bool autoShelve = false)
        {
            log ??= _ => { };

            if (manager == null)
            {
                SafeLog(log, "[Switch] No SVN manager available.");
                return false;
            }

            if (plan == null || !plan.Ok)
            {
                SafeLog(log, $"[Switch] {plan?.Message ?? "No plan."}");
                return false;
            }

            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(manager.WorkingDir))
            {
                SafeLog(log, "[Switch] Aborted: WorkingDir is empty.");
                return false;
            }

            string workingDir = manager.WorkingDir.Trim();

            if (!string.IsNullOrWhiteSpace(plan.WorkingDir) &&
                !PathsEqual(plan.WorkingDir, workingDir))
            {
                SafeLog(log, "[Switch] Aborted: switch plan belongs to another project.");
                SafeLog(log, $"[Switch] Plan project   : {plan.WorkingDir}");
                SafeLog(log, $"[Switch] Current project: {workingDir}");
                SafeLog(log, "[Switch] Prepare the switch again.");
                return false;
            }

            // Hard guard: a stale or edited plan must never switch the
            // container, another branch, or another repository.
            SvnPathSettings paths;
            SvnWcInfo currentWc;
            string repoRoot;
            string targetRepoPath;
            string targetUrl;

            try
            {
                paths = await SvnPathSettings
                    .LoadForAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (paths == null)
                {
                    SafeLog(log, "[Switch] Aborted: path settings are unavailable.");
                    return false;
                }

                string resolvedOpDir = await paths
                    .ResolveOperationDirAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(plan.OpDir) ||
                    !Directory.Exists(plan.OpDir) ||
                    string.IsNullOrWhiteSpace(resolvedOpDir) ||
                    !PathsEqual(plan.OpDir, resolvedOpDir))
                {
                    SafeLog(log, "[Switch] Aborted: switch plan anchor is stale or points at the container.");
                    SafeLog(log, $"[Switch] Plan anchor    : {plan.OpDir}");
                    SafeLog(log, $"[Switch] Resolved anchor: {resolvedOpDir}");
                    SafeLog(log, "[Switch] Prepare the switch again.");
                    return false;
                }

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    SafeLog(log, "[Switch] Aborted: project changed. Prepare the switch again.");
                    return false;
                }

                currentWc = await SvnWcInfo
                    .ReadAsync(plan.OpDir, token)
                    .ConfigureAwait(false);

                if (currentWc == null ||
                    currentWc.IsContainerCheckout(paths) ||
                    IsDescendantOfTrunk(currentWc.RepoPath, paths))
                {
                    SafeLog(log, "[Switch] Aborted: operation directory is not a branch root.");
                    return false;
                }

                repoRoot = NormalizeRepoRoot(currentWc.RepoRoot);

                if (repoRoot == null)
                {
                    SafeLog(log, "[Switch] Aborted: repository root is unknown.");
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(plan.RepoRoot) &&
                    !string.Equals(
                        SVNMerge.Normalize(plan.RepoRoot),
                        SVNMerge.Normalize(repoRoot),
                        StringComparison.Ordinal))
                {
                    SafeLog(log, "[Switch] Aborted: repository changed since the plan was prepared.");
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(plan.CurrentUrl) &&
                    !string.Equals(
                        SVNMerge.Normalize(plan.CurrentUrl),
                        SVNMerge.Normalize(currentWc.Url),
                        StringComparison.Ordinal))
                {
                    SafeLog(log, "[Switch] Aborted: working copy branch changed since the plan was prepared.");
                    SafeLog(log, $"[Switch] Plan current   : {plan.CurrentUrl}");
                    SafeLog(log, $"[Switch] Actual current : {currentWc.Url}");
                    SafeLog(log, "[Switch] Prepare the switch again.");
                    return false;
                }

                if (!SvnLayoutResolver.TryNormalizeRepoPath(
                        plan.TargetRepoPath,
                        out targetRepoPath,
                        out string targetError))
                {
                    SafeLog(log, "[Switch] Aborted: invalid switch target: " + targetError);
                    return false;
                }

                if (IsContainerRepoPath(targetRepoPath, paths) ||
                    IsDescendantOfTrunk(targetRepoPath, paths))
                {
                    SafeLog(log, $"[Switch] Aborted: target '{targetRepoPath}' is not a trunk/branch/tag root.");
                    return false;
                }

                if (string.Equals(
                        targetRepoPath,
                        currentWc.RepoPath,
                        StringComparison.Ordinal))
                {
                    SafeLog(log, $"[Switch] Already on '{targetRepoPath}'.");
                    return false;
                }

                targetUrl = SvnLayoutResolver.BuildUrl(repoRoot, targetRepoPath);

                if (!string.Equals(
                        SVNMerge.Normalize(plan.TargetUrl),
                        SVNMerge.Normalize(targetUrl),
                        StringComparison.Ordinal))
                {
                    SafeLog(log, "[Switch] Aborted: switch plan target URL does not match its repo path.");
                    SafeLog(log, $"[Switch] Plan target    : {plan.TargetUrl}");
                    SafeLog(log, $"[Switch] Expected target: {targetUrl}");
                    SafeLog(log, "[Switch] Prepare the switch again.");
                    return false;
                }

                paths.RepoRootUrl = repoRoot;

                if (!await RemotePathExistsAsync(targetUrl, plan.OpDir, token)
                        .ConfigureAwait(false))
                {
                    SafeLog(log, $"[Switch] Aborted: target '{targetRepoPath}' no longer exists in the repository.");
                    return false;
                }

                bool reportStale =
                    plan.Report == null ||
                    plan.PreparedUtc == default ||
                    DateTime.UtcNow - plan.PreparedUtc > PlanFreshness ||
                    !string.Equals(
                        plan.Report.SourceRepoPath,
                        targetRepoPath,
                        StringComparison.Ordinal) ||
                    !string.Equals(
                        plan.Report.TargetRepoPath,
                        currentWc.RepoPath,
                        StringComparison.Ordinal);

                if (reportStale)
                {
                    plan.Report = await SvnAncestryGate.ValidateAsync(
                        plan.OpDir, paths, targetRepoPath, token)
                        .ConfigureAwait(false);

                    if (plan.Report == null || !plan.Report.Ok)
                    {
                        SafeLog(log, "[Switch] Aborted: ancestry validation failed.");
                        if (plan.Report?.Errors != null)
                        {
                            foreach (string error in plan.Report.Errors)
                                SafeLog(log, "[Switch] " + error);
                        }

                        return false;
                    }
                }

                // Local changes are re-read now, not trusted from
                // prepare time: edits made after preparing must be
                // shelved (autoShelve) or at least reported as carried.
                plan.HasLocalChanges = await HasLocalModificationsAsync(
                    plan.OpDir, token).ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                {
                    SafeLog(log, "[Switch] Aborted: project changed. Prepare the switch again.");
                    return false;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SafeLog(log, $"[Switch] Aborted: could not verify switch plan: {ex.Message}");
                return false;
            }

            plan.WorkingDir = workingDir;
            plan.RepoRoot = repoRoot;
            plan.CurrentUrl = currentWc.Url?.Trim().TrimEnd('/');
            plan.CurrentRepoPath = currentWc.RepoPath;
            plan.CurrentLabel = currentWc.BranchLabel(paths);
            plan.TargetRepoPath = targetRepoPath;
            plan.TargetUrl = targetUrl;

            SafeLog(log, $"[Switch] Current: {plan.CurrentUrl} ({plan.CurrentLabel})");
            SafeLog(log, $"[Switch] Target : {plan.TargetUrl}");
            SafeLog(log, $"[Switch] Anchor : {plan.OpDir}");

            if (plan.HasLocalChanges)
            {
                if (autoShelve)
                {
                    var shelve = manager.GetModule<SVNShelve>();
                    if (shelve == null)
                    {
                        // autoShelve was requested explicitly: carrying
                        // the changes over silently would break that
                        // promise, so abort instead.
                        SafeLog(log, "[Switch] Shelve module unavailable. Switch aborted; local changes were not carried over.");
                        return false;
                    }

                    string shelfName =
                        $"AutoSwitch_{GetSafeShelfName(plan.CurrentLabel)}_To_{GetSafeShelfName(plan.TargetRepoPath)}_{DateTime.Now:yyyyMMdd_HHmmss_fff}";

                    SafeLog(log, $"[Switch] Local changes detected - creating shelf: {shelfName}");

                    bool shelveOk;
                    try
                    {
                        shelveOk = await shelve.Shelve(shelfName, requireCleanWorkingCopy: false)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        SafeLog(log, $"[Switch] Cancelled during shelve. A shelf named '{shelfName}' may already exist; check the Shelves panel.");
                        throw;
                    }
                    catch (Exception ex)
                    {
                        SafeLog(log, $"[Switch] Shelve failed: {ex.Message}. Switch aborted, nothing was changed.");
                        return false;
                    }

                    if (!shelveOk)
                    {
                        SafeLog(log, "[Switch] Shelve failed. Switch aborted, nothing was changed.");
                        return false;
                    }

                    // Record the shelf before any cancellation check so
                    // its name can never be lost.
                    plan.ShelfName = shelfName;
                    SafeLog(log, $"[Switch] Local changes saved as: {shelfName}");

                    try
                    {
                        token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException)
                    {
                        SafeLog(log, $"[Switch] Cancelled after shelve. Your changes are safe in shelf: {shelfName}");
                        throw;
                    }

                    bool stillDirty = await HasLocalModificationsAsync(plan.OpDir, token)
                        .ConfigureAwait(false);

                    if (stillDirty)
                    {
                        SafeLog(log, $"[Switch] Working copy is still not clean after shelve. Aborting. Your changes are safe in shelf: {shelfName}");
                        return false;
                    }
                }
                else
                {
                    // Truthful: svn switch keeps uncommitted changes and
                    // merges them into the target.
                    SafeLog(log, "[Switch] Working copy has uncommitted changes - 'svn switch' will carry them over to the target.");
                    SafeLog(log, "[Switch] Nothing is lost; any conflicts are postponed for manual resolution.");
                }
            }

            // -q (--quiet): svn wypisuje tylko podsumowanie i konflikty, bez
            // listy kazdego pliku. Przy dziesiatkach tysiecy plikow pelna
            // lista w jednym stringu zawiesza TMP.
            string args =
                $"switch -q {SvnMergeUrlResolver.EscapeSvnArg(plan.TargetUrl)} " +
                "--non-interactive --accept postpone";

            bool switchStarted = false;

            try
            {
                switchStarted = true;

                string output = await SvnRunner.RunAsync(args, plan.OpDir, true, token)
                    .ConfigureAwait(false);

                RouteOutputSafe(output, log);

                string svnError =
                    SvnMergeCommandRunner.ExtractSvnError(output);

                SvnWcInfo verifiedWc = await SvnWcInfo
                    .ReadAsync(plan.OpDir, token)
                    .ConfigureAwait(false);

                bool onTarget = verifiedWc != null &&
                    string.Equals(
                        SVNMerge.Normalize(verifiedWc.Url),
                        SVNMerge.Normalize(plan.TargetUrl),
                        StringComparison.Ordinal);

                if (!string.IsNullOrEmpty(svnError) || !onTarget)
                {
                    if (!string.IsNullOrEmpty(svnError))
                        SafeLog(log, "[Switch] SVN reported an error: " + svnError);

                    SafeLog(log,
                        $"[Switch] Working copy is now on '{verifiedWc?.Url ?? "unknown"}', " +
                        $"not on the target '{plan.TargetUrl}'.");

                    if (onTarget)
                    {
                        SafeLog(log, "[Switch] The switch reached the target but did not finish cleanly; refreshing UI to the actual state.");
                        await RefreshAfterSwitchAsync(manager, plan, token, log)
                            .ConfigureAwait(false);
                    }

                    LogShelfSafe(plan, log);
                    return false;
                }

                // 'switch' already brings the WC to HEAD of the target;
                // this is only a safety net, and its failure does not
                // undo a verified switch.
                try
                {
                    string updateOutput = await SvnRunner.RunAsync(
                        "update -q --non-interactive --accept postpone",
                        plan.OpDir, true, token).ConfigureAwait(false);

                    RouteOutputSafe(updateOutput, log);

                    string updateError =
                        SvnMergeCommandRunner.ExtractSvnError(updateOutput);

                    if (!string.IsNullOrEmpty(updateError))
                    {
                        SafeLog(log, "[Switch] Warning: post-switch update reported: " + updateError);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception updateEx)
                {
                    SafeLog(log, $"[Switch] Warning: post-switch update failed: {updateEx.Message}");
                }

                token.ThrowIfCancellationRequested();

                await RefreshAfterSwitchAsync(manager, plan, token, log)
                    .ConfigureAwait(false);

                SafeLog(log, $"[Switch] Switched to '{plan.TargetRepoPath}'.");

                if (!string.IsNullOrWhiteSpace(plan.ShelfName))
                    SafeLog(log, $"[Switch] Restore your previous changes from the Shelves panel: {plan.ShelfName}");

                return true;
            }
            catch (OperationCanceledException)
            {
                SafeLog(log, "[Switch] Cancelled.");

                if (switchStarted)
                    await LogActualStateAsync(plan, log).ConfigureAwait(false);

                LogShelfSafe(plan, log);
                throw;
            }
            catch (Exception ex) when (SvnMergeCommandRunner.IsAncestryError(ex))
            {
                string anchor = string.Empty;
                try { anchor = SvnPathSettings.LoadFor(workingDir)?.WcAnchorLocalPath ?? string.Empty; }
                catch { }

                SafeLog(log, $"[Switch] Ancestry rejected by SVN: {ex.Message}");
                SafeLog(log, "[Switch] This is a path/history configuration problem, not something to bypass:");
                if (!string.IsNullOrEmpty(anchor))
                    SafeLog(log, $"[Switch]  - WC anchor: '{anchor}'");
                SafeLog(log, "[Switch]  - Target must share history with the WC (created via 'svn copy', not 'svn add')");
                SafeLog(log, "[Switch]  - Check Settings > Path Settings and run ancestry validation");

                if (switchStarted)
                    await LogActualStateAsync(plan, log).ConfigureAwait(false);

                LogShelfSafe(plan, log);
                return false;
            }
            catch (Exception ex)
            {
                SafeLog(log, $"[Switch] Error: {ex.Message}");

                if (switchStarted)
                    await LogActualStateAsync(plan, log).ConfigureAwait(false);

                LogShelfSafe(plan, log);
                return false;
            }
        }

        public static async Task<bool> SwitchAsync(
            SVNManager manager,
            string targetName,
            bool isTag,
            CancellationToken token,
            Action<string> log,
            bool autoShelve = false)
        {
            log ??= _ => { };

            SvnSwitchPlan plan = await PrepareSwitchAsync(manager, targetName, isTag, token)
                .ConfigureAwait(false);

            if (!plan.Ok)
            {
                SafeLog(log, $"[Switch] {plan.Message}");
                if (plan.Report != null)
                    SvnPathSettingsOperations.LogReport(plan.Report, log);
                return false;
            }

            if (plan.HasLocalChanges && !autoShelve)
            {
                SafeLog(log, "[Switch] WC has changes - shelve/commit first.");
                return false;
            }

            return await ExecuteSwitchAsync(manager, plan, token, log, autoShelve)
                .ConfigureAwait(false);
        }

        private static async Task RefreshAfterSwitchAsync(
            SVNManager manager,
            SvnSwitchPlan plan,
            CancellationToken token,
            Action<string> log)
        {
            await RefreshBarAsync(manager, plan, token, log).ConfigureAwait(false);

            if (!IsCurrentWorkingDir(manager, plan.WorkingDir))
            {
                SafeLog(log, "[Switch] Project changed after switch; status/anchor refresh skipped for the new project.");
                return;
            }

            try
            {
                await manager.RefreshStatus().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SafeLog(log, $"[Switch] Warning: status refresh failed: {ex.Message}");
            }

            if (!IsCurrentWorkingDir(manager, plan.WorkingDir))
                return;

            try
            {
                await SvnPathSettings.RememberAnchorForAsync(
                        plan.WorkingDir, plan.OpDir, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SafeLog(log, $"[Switch] Warning: could not remember WC anchor: {ex.Message}");
            }
        }

        private static async Task LogActualStateAsync(
            SvnSwitchPlan plan,
            Action<string> log)
        {
            try
            {
                SvnWcInfo actual = await SvnWcInfo
                    .ReadAsync(plan.OpDir, CancellationToken.None)
                    .ConfigureAwait(false);

                SafeLog(log,
                    $"[Switch] Working copy is actually on '{actual?.Url ?? "unknown"}' " +
                    $"(target was '{plan.TargetUrl}').");
            }
            catch (Exception ex)
            {
                SafeLog(log, "[Switch] Could not verify the working copy state: " + ex.Message);
            }
        }

        private static void LogShelfSafe(SvnSwitchPlan plan, Action<string> log)
        {
            if (!string.IsNullOrWhiteSpace(plan?.ShelfName))
                SafeLog(log, $"[Switch] Your local changes are SAFE in shelf: {plan.ShelfName}");
        }

        private static void RouteOutputSafe(string output, Action<string> log)
        {
            try
            {
                SvnSwitchOutputRouter.RouteOutput(
                    output,
                    message => SafeLog(log, message));
            }
            catch (Exception ex)
            {
                SafeLog(log, "[Switch] Output routing failed: " + ex.Message);
            }
        }

        private static async Task RefreshBarAsync(
            SVNManager manager,
            SvnSwitchPlan plan,
            CancellationToken token,
            Action<string> log)
        {
            var bar = manager.GetModule<SVNBar>();
            SVNProject project = manager.CurrentProject;

            if (bar == null || project == null)
                return;

            try
            {
                var newSnapshot = await bar.BuildSnapshotAsync(
                    project,
                    plan.OpDir,
                    token,
                    scheduleHeavyData: false).ConfigureAwait(false);

                if (newSnapshot == null || !newSnapshot.IsValid)
                    return;

                if (!ReferenceEquals(manager.CurrentProject, project) ||
                    !IsCurrentWorkingDir(manager, plan.WorkingDir))
                {
                    return;
                }

                manager.CurrentSnapshot = newSnapshot;

                // Rendering touches Unity UI: this continuation runs on a
                // background thread (ConfigureAwait(false) everywhere).
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    try
                    {
                        if (!TrySetBarStateIdle(bar))
                        {
                            SafeLog(log, "[Switch] Warning: could not reset SVNBar state (no public API and '_state' field not found).");
                        }

                        bar.RenderFromSnapshot(newSnapshot);
                    }
                    catch (Exception ex)
                    {
                        SafeLog(log, $"[Switch] Warning: failed to render status bar: {ex.Message}");
                    }
                });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SafeLog(log, $"[Switch] Warning: failed to auto-update status bar: {ex.Message}");
            }
        }

        private static async Task<string> ResolveSwitchTargetAsync(
            string opDir,
            SvnPathSettings paths,
            string repoRoot,
            string name,
            bool isTag,
            CancellationToken token)
        {
            if (!SvnLayoutResolver.TryNormalizeRepoPath(name, out string p, out string err))
                throw new SvnPathException(err);

            string trunkName = PathName(paths.TrunkPath, "trunk");
            string branchesName = PathName(paths.BranchesPath, "branches");
            string tagsName = PathName(paths.TagsPath, "tags");

            var candidates = new List<string>();

            if (string.Equals(p, paths.TrunkRepoPath, StringComparison.Ordinal) ||
                string.Equals(p, trunkName, StringComparison.Ordinal))
            {
                if (isTag)
                    throw new SvnPathException($"'{name}' is trunk, not a tag.");

                candidates.Add(paths.TrunkRepoPath);
            }
            else if (p.StartsWith(paths.BranchesRepoPath + "/", StringComparison.Ordinal))
            {
                if (isTag)
                    throw new SvnPathException($"'{name}' is a branch path, not a tag.");

                candidates.Add(p);
            }
            else if (p.StartsWith(paths.TagsRepoPath + "/", StringComparison.Ordinal))
            {
                candidates.Add(p);
            }
            else if (p.StartsWith(branchesName + "/", StringComparison.Ordinal))
            {
                if (isTag)
                    throw new SvnPathException($"'{name}' is a branch path, not a tag.");

                candidates.Add(SvnLayoutResolver.ResolveSourceRepoPath(p, paths));
            }
            else if (p.StartsWith(tagsName + "/", StringComparison.Ordinal))
            {
                candidates.Add(SvnLayoutResolver.ResolveSourceRepoPath(p, paths));
            }
            else if (p.StartsWith(trunkName + "/", StringComparison.Ordinal))
            {
                throw new SvnPathException(
                    $"'{name}' is a subfolder of trunk, not a switch target.");
            }
            else
            {
                // Bare and nested names: "New" and "feature/New" both
                // resolve under branches/ (and tags/ when ambiguous).
                if (isTag)
                {
                    candidates.Add($"{paths.TagsRepoPath}/{p}");
                }
                else
                {
                    candidates.Add($"{paths.BranchesRepoPath}/{p}");
                    candidates.Add($"{paths.TagsRepoPath}/{p}");
                }
            }

            var existing = new List<string>();
            var checkedPaths = new List<string>();

            foreach (string candidate in candidates.Distinct(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();

                string url = SvnLayoutResolver.BuildUrl(repoRoot, candidate);
                checkedPaths.Add($"  - {candidate}");

                if (await RemotePathExistsAsync(url, opDir, token).ConfigureAwait(false))
                    existing.Add(candidate);
            }

            if (existing.Count == 1)
                return existing[0];

            if (existing.Count > 1)
            {
                throw new SvnPathException(
                    $"Name '{name}' is ambiguous. Found in:\n" +
                    string.Join("\n", existing.Select(x => "  " + x)));
            }

            throw new SvnPathException(
                $"Could not find '{name}' in the repository.\n\n" +
                $"Checked paths:\n{string.Join("\n", checkedPaths)}\n\n" +
                "POSSIBLE CAUSES:\n" +
                "1. Branch/tag with this exact name does not exist (click 'Refresh' in the Branch panel).\n" +
                "2. Name is case-sensitive (e.g., 'new' vs 'New').\n" +
                "3. The branch is nested (e.g., 'feature/New' instead of just 'New').\n" +
                "4. Repository has a custom structure (check Settings > Path Settings).");
        }

        private static string PathName(string value, string fallback)
        {
            string trimmed = (value ?? string.Empty).Trim().Trim('/');
            return trimmed.Length == 0 ? fallback : trimmed;
        }

        private static async Task<bool> RemotePathExistsAsync(
            string url, string opDir, CancellationToken token)
        {
            string output;
            try
            {
                // Trailing '@' clears peg-revision ambiguity if the URL
                // contains '@'.
                output = await SvnRunner.RunAsync(
                    $"info --xml --non-interactive {SvnMergeUrlResolver.EscapeSvnArg(url + "@")}",
                    opDir, false, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsNotFoundException(ex))
            {
                return false;
            }
            catch (Exception ex)
            {
                // Network/auth/server failure must NOT be reported as
                // "branch does not exist".
                throw new SvnPathException($"Could not query '{url}':\n{GetMessages(ex)}");
            }

            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                if (ContainsNotFoundCode(svnError))
                    return false;

                throw new SvnPathException($"Could not query '{url}':\n{svnError}");
            }

            if (string.IsNullOrWhiteSpace(output))
                throw new SvnPathException($"SVN returned an empty response for '{url}'.");

            XDocument doc;
            try { doc = ParseXmlSafe(output); }
            catch (Exception ex)
            {
                throw new SvnPathException($"SVN info returned invalid XML for '{url}': {ex.Message}");
            }

            XElement entry = doc.Root?.Element("entry");

            if (entry == null)
                throw new SvnPathException($"SVN info returned no entry for '{url}'.");

            string kind = (string)entry.Attribute("kind");
            return string.IsNullOrEmpty(kind) ||
                   string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<bool> HasLocalModificationsAsync(
            string opDir, CancellationToken token)
        {
            // Same definition as merge pending changes (-q status, tree
            // conflicts, unversioned/ignored/external do not count),
            // without building a huge status XML string.
            int pending = await SvnMergeGuard
                .CountPendingChangesAsync(opDir, token)
                .ConfigureAwait(false);

            if (pending == int.MaxValue)
            {
                // Fail closed: never assume "clean" when status could
                // not be read.
                throw new SvnPathException(
                    "Could not read working-copy status.");
            }

            return pending > 0;
        }

        public static async Task<string> GetCurrentBranchLabelAsync(
            SVNManager manager, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();

                if (manager == null || string.IsNullOrWhiteSpace(manager.WorkingDir))
                    return "unknown";

                string workingDir = manager.WorkingDir.Trim();

                SvnPathSettings paths = await SvnPathSettings
                    .LoadForAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (paths == null || !IsCurrentWorkingDir(manager, workingDir))
                    return "unknown";

                string opDir = await paths
                    .ResolveOperationDirAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(opDir) ||
                    !Directory.Exists(opDir) ||
                    !IsCurrentWorkingDir(manager, workingDir))
                {
                    return "unknown";
                }

                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token)
                    .ConfigureAwait(false);

                if (!IsCurrentWorkingDir(manager, workingDir))
                    return "unknown";

                return wc?.BranchLabel(paths) ?? "unknown";
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return "unknown";
            }
        }

        private static bool IsCurrentWorkingDir(
            SVNManager manager,
            string workingDir)
        {
            return manager != null &&
                   PathsEqual(manager.WorkingDir, workingDir);
        }

        private static bool PathsEqual(string left, string right)
        {
            return string.Equals(
                NormalizePathForCompare(left),
                NormalizePathForCompare(right),
                PathComparison);
        }

        private static string NormalizePathForCompare(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string trimmed = path.Trim();

            try
            {
                trimmed = Path.GetFullPath(trimmed);
            }
            catch
            {
            }

            trimmed = trimmed.Replace('\\', '/').TrimEnd('/');
            return trimmed.Length == 0 ? "/" : trimmed;
        }

        private static string NormalizeRepoRoot(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string root = value.Trim().TrimEnd('/');

            if (root.Any(char.IsControl) ||
                root.Any(char.IsWhiteSpace) ||
                !root.Contains("://") ||
                !string.IsNullOrEmpty(
                    SvnMergeCommandRunner.ExtractSvnError(root)))
            {
                return null;
            }

            return root;
        }

        private static bool IsContainerRepoPath(
            string repoPath,
            SvnPathSettings paths)
        {
            if (string.IsNullOrEmpty(repoPath) || paths == null)
                return true;

            return string.Equals(repoPath, paths.LayoutRootNorm, StringComparison.Ordinal) ||
                   string.Equals(repoPath, paths.BranchesRepoPath, StringComparison.Ordinal) ||
                   string.Equals(repoPath, paths.TagsRepoPath, StringComparison.Ordinal) ||
                   IsAncestor(repoPath, paths.TrunkRepoPath) ||
                   IsAncestor(repoPath, paths.BranchesRepoPath) ||
                   IsAncestor(repoPath, paths.TagsRepoPath);
        }

        private static bool IsDescendantOfTrunk(
            string repoPath,
            SvnPathSettings paths)
        {
            return !string.IsNullOrEmpty(repoPath) &&
                   paths != null &&
                   repoPath.StartsWith(
                       paths.TrunkRepoPath + "/",
                       StringComparison.Ordinal);
        }

        private static bool IsAncestor(string ancestor, string path)
        {
            return !string.IsNullOrEmpty(ancestor) &&
                   !string.IsNullOrEmpty(path) &&
                   path.StartsWith(ancestor + "/", StringComparison.Ordinal);
        }

        private static void SafeLog(Action<string> log, string message)
        {
            try
            {
                log?.Invoke(message);
            }
            catch
            {
                // A broken log sink must not abort or mask a switch.
            }
        }

        private static bool TrySetBarStateIdle(SVNBar bar)
        {
            if (bar == null) return false;

            if (BarSetIdleMethod != null)
            {
                try
                {
                    BarSetIdleMethod.Invoke(bar, Array.Empty<object>());
                    return true;
                }
                catch (TargetInvocationException) { }
                catch { }
            }

            if (BarStateProperty != null && BarStateProperty.CanWrite &&
                BarStateProperty.PropertyType == typeof(BarState))
            {
                try
                {
                    BarStateProperty.SetValue(bar, BarState.Idle);
                    return true;
                }
                catch { }
            }

            if (BarStateField != null && BarStateField.FieldType == typeof(BarState))
            {
                try
                {
                    BarStateField.SetValue(bar, BarState.Idle);
                    return true;
                }
                catch { }
            }

            return false;
        }

        private static XDocument ParseXmlSafe(string xml)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 10000000
            };

            using var sr = new StringReader(xml);
            using var reader = XmlReader.Create(sr, settings);
            return XDocument.Load(reader, LoadOptions.None);
        }

        private static string GetSafeShelfName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "unnamed";

            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');

            string safe = sb.ToString().Trim('_');

            if (safe.Length > 60)
                safe = safe.Substring(0, 60).TrimEnd('_', '-');

            return string.IsNullOrEmpty(safe) ? "unnamed" : safe;
        }

        private static bool ContainsNotFoundCode(string value) =>
            !string.IsNullOrWhiteSpace(value) &&
            (value.IndexOf("E160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
             value.IndexOf("W160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
             value.IndexOf("E200009", StringComparison.OrdinalIgnoreCase) >= 0);

        private static bool IsNotFoundException(Exception ex)
        {
            return ContainsNotFoundCode(GetMessages(ex));
        }

        private static string GetMessages(Exception exception)
        {
            var messages = new List<string>();
            var pending = new Stack<Exception>();
            var seen = new HashSet<Exception>();

            if (exception != null)
                pending.Push(exception);

            while (pending.Count > 0)
            {
                Exception current = pending.Pop();

                if (current == null || !seen.Add(current))
                    continue;

                if (!string.IsNullOrWhiteSpace(current.Message))
                    messages.Add(current.Message);

                if (current is AggregateException aggregate)
                {
                    foreach (Exception inner in aggregate.InnerExceptions)
                        pending.Push(inner);
                }
                else if (current.InnerException != null)
                {
                    pending.Push(current.InnerException);
                }
            }

            return string.Join("\n", messages);
        }
    }
}
