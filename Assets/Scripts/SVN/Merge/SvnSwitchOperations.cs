using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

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
        public SvnAncestryReport Report;
    }

    public static class SvnSwitchOperations
    {
        public static async Task<SvnSwitchPlan> PrepareSwitchAsync(
            SVNManager manager,
            string targetName,
            bool isTag,
            CancellationToken token)
        {
            var plan = new SvnSwitchPlan();

            try
            {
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

                SvnPathSettings paths = SvnPathSettings.LoadFor(manager.WorkingDir);
                string opDir = paths.GetOperationDir(manager.WorkingDir);

                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(paths.RepoRootUrl))
                    paths.RepoRootUrl = wc.RepoRoot;

                plan.OpDir = opDir;
                plan.CurrentUrl = wc.Url;
                plan.CurrentLabel = wc.BranchLabel(paths);

                string repoPath = await ResolveSwitchTargetAsync(
                    opDir, paths, targetName, isTag, token).ConfigureAwait(false);

                string targetUrl = SvnLayoutResolver.BuildUrl(paths.RepoRootUrl, repoPath);

                plan.TargetRepoPath = repoPath;
                plan.TargetUrl = targetUrl;

                if (Normalize(targetUrl) == Normalize(wc.Url))
                {
                    plan.Message = $"Already on '{targetName}'.";
                    return plan;
                }

                plan.Report = await SvnAncestryGate.ValidateAsync(
                    opDir, paths, repoPath, token).ConfigureAwait(false);

                plan.HasLocalChanges = await HasLocalModificationsAsync(opDir, token).ConfigureAwait(false);

                plan.Ok = plan.Report.Ok;
                plan.Message = plan.Ok ? "OK" : string.Join("\n", plan.Report.Errors);

                return plan;
            }
            catch (SvnPathException ex)
            {
                plan.Message = ex.Message;
                return plan;
            }
        }

        public static async Task<bool> ExecuteSwitchAsync(
    SVNManager manager,
    SvnSwitchPlan plan,
    CancellationToken token,
    Action<string> log)
        {
            log ??= _ => { };

            if (plan == null || !plan.Ok)
            {
                log($"[Switch] {plan?.Message ?? "No plan."}");
                return false;
            }

            if (plan.HasLocalChanges)
            {
                log("[Switch] Working copy has uncommitted changes.");
                log("[Switch] Shelve or commit before switching.");
            }

            log($"[Switch] Current: {plan.CurrentUrl} ({plan.CurrentLabel})");
            log($"[Switch] Target : {plan.TargetUrl}");
            log($"[Switch] Anchor : {plan.OpDir}");

            string args =
                $"switch {SvnMergeUrlResolver.EscapeSvnArg(plan.TargetUrl)} " +
                "--non-interactive --accept postpone";

            try
            {
                string output = await SvnRunner.RunAsync(args, plan.OpDir, true, token)
                    .ConfigureAwait(false);

                log($"[Switch] {output}");

                // 1. Aktualizujemy pliki w nowym katalogu
                await SvnRunner.RunAsync("update", plan.OpDir, true, token).ConfigureAwait(false);

                // === WYMUSZENIE AKTUALIZACJI PASKA STATUSU (SVNBar) ===
                var bar = manager.GetModule<SVNBar>();
                if (bar != null && manager.CurrentProject != null)
                {
                    try
                    {
                        // A. Budujemy świeży snapshot dla przełączonego katalogu (plan.OpDir)
                        var newSnapshot = await bar.BuildSnapshotAsync(
                            manager.CurrentProject,
                            plan.OpDir,
                            token,
                            scheduleHeavyData: false).ConfigureAwait(false);

                        if (newSnapshot != null && newSnapshot.IsValid)
                        {
                            manager.CurrentSnapshot = newSnapshot;

                            // B. Bezpiecznie resetujemy wewnętrzny stan paska na Idle, 
                            // aby odblokować metodę renderującą (która normalnie by to zablokowała)
                            var stateField = typeof(SVNBar).GetField("_state", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            stateField?.SetValue(bar, BarState.Idle);

                            // C. Renderujemy zaktualizowany snapshot na ekranie
                            bar.RenderFromSnapshot(newSnapshot);
                        }
                    }
                    catch (Exception ex)
                    {
                        // W razie problemów z aktualizacją paska, nie przerywamy całej operacji switcha
                        log($"[Switch] Warning: Failed to auto-update status bar: {ex.Message}");
                    }
                }
                // ========================================================

                // 2. Odświeżamy drzewo plików i statusy w głównym panelu
                await manager.RefreshStatus().ConfigureAwait(false);

                log($"[Switch] Switched to '{plan.TargetRepoPath}'.");
                return true;
            }
            catch (OperationCanceledException)
            {
                log("[Switch] Cancelled.");
                throw;
            }
            catch (Exception ex) when (IsAncestryError(ex))
            {
                log($"[Switch] E195012: {ex.Message}");
                log("[Switch] This is a path configuration error, not something to bypass:");
                log($"[Switch]  - WC anchor: '{SvnPathSettings.LoadFor(manager.WorkingDir).WcAnchorLocalPath}'");
                log("[Switch]  - Target must share history with WC (svn copy, not svn add)");
                log("[Switch]  - Check Settings > Path Settings and Validate ancestry");
                return false;
            }
            catch (Exception ex)
            {
                log($"[Switch] Error: {ex.Message}");
                return false;
            }
        }

        public static async Task<bool> SwitchAsync(
            SVNManager manager,
            string targetName,
            bool isTag,
            CancellationToken token,
            Action<string> log)
        {
            SvnSwitchPlan plan = await PrepareSwitchAsync(manager, targetName, isTag, token)
                .ConfigureAwait(false);

            if (!plan.Ok)
            {
                log?.Invoke($"[Switch] {plan.Message}");
                if (plan.Report != null)
                    SvnPathSettingsOperations.LogReport(plan.Report, log);
                return false;
            }

            if (plan.HasLocalChanges)
            {
                log?.Invoke("[Switch] WC has changes — shelve/commit first.");
                return false;
            }

            return await ExecuteSwitchAsync(manager, plan, token, log).ConfigureAwait(false);
        }

        static async Task<string> ResolveSwitchTargetAsync(
    string opDir,
    SvnPathSettings paths,
    string name,
    bool isTag,
    CancellationToken token)
        {
            if (!SvnLayoutResolver.TryNormalizeRepoPath(name, out string p, out string err))
                throw new SvnPathException(err);

            // If it's a full path (e.g., "branches/New"), use it directly
            if (p.Contains("/"))
                return SvnLayoutResolver.ResolveSourceRepoPath(p, paths);

            List<string> candidates = new List<string>();
            List<string> checkedUrls = new List<string>();

            if (isTag)
            {
                candidates.Add($"{paths.TagsRepoPath}/{p}");
            }
            else
            {
                if (p.Equals(paths.TrunkPath, StringComparison.Ordinal))
                    candidates.Add(paths.TrunkRepoPath);

                candidates.Add($"{paths.BranchesRepoPath}/{p}");
                candidates.Add($"{paths.TagsRepoPath}/{p}");
            }

            List<string> existing = new List<string>();

            foreach (string candidate in candidates)
            {
                string url = SvnLayoutResolver.BuildUrl(paths.RepoRootUrl, candidate);
                checkedUrls.Add($"  - {candidate}");

                if (await RemotePathExistsAsync(url, opDir, token).ConfigureAwait(false))
                {
                    existing.Add(candidate);
                }
            }

            if (existing.Count == 1)
                return existing[0];

            if (existing.Count > 1)
                throw new SvnPathException(
                    $"Name '{name}' is ambiguous. Found in:\n" +
                    string.Join("\n", existing.Select(x => "  " + x)));

            // === CLEAR, ACTIONABLE ERROR MESSAGE ===
            string triedList = string.Join("\n", checkedUrls);
            throw new SvnPathException(
                $"Could not find '{name}' in the repository.\n\n" +
                $"Checked paths:\n{triedList}\n\n" +
                $"POSSIBLE CAUSES:\n" +
                $"1. Branch/tag with this exact name does not exist (click 'Refresh' in the Branch panel).\n" +
                $"2. Name is case-sensitive (e.g., 'new' vs 'New').\n" +
                $"3. The branch is nested (e.g., 'feature/New' instead of just 'New').\n" +
                $"4. Repository has a custom structure (check Settings > Path Settings).");
        }

        static async Task<bool> RemotePathExistsAsync(
            string url, string opDir, CancellationToken token)
        {
            try
            {
                string output = await SvnRunner.RunAsync(
                    $"info --xml --non-interactive {SvnMergeUrlResolver.EscapeSvnArg(url)}",
                    opDir, false, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output) || IsSvnErrorOutput(output))
                    return false;

                XmlDocument doc = new XmlDocument();
                doc.LoadXml(output);
                return doc.SelectSingleNode("info/entry") != null;
            }
            catch
            {
                // If svn info throws an exception (e.g., path doesn't exist, network issue), 
                // it simply means the path is not valid. Return false safely.
                return false;
            }
        }

        static async Task<bool> HasLocalModificationsAsync(string opDir, CancellationToken token)
        {
            string output = await SvnRunner.RunAsync(
                "status --xml --non-interactive", opDir, false, token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(output) || IsSvnErrorOutput(output))
                return false;

            try
            {
                XmlDocument doc = new XmlDocument();
                doc.LoadXml(output);

                XmlNodeList entries = doc.SelectNodes("status/target/entry");
                if (entries == null) return false;

                foreach (XmlNode entry in entries)
                {
                    string item = entry.SelectSingleNode("wc-status")?.Attributes?["item"]?.Value;
                    if (string.IsNullOrEmpty(item)) continue;

                    bool clean = item == "normal" || item == "unversioned" || item == "ignored";
                    if (!clean) return true;
                }

                return false;
            }
            catch (XmlException)
            {
                return false;
            }
        }

        public static async Task<string> GetCurrentBranchLabelAsync(
            SVNManager manager, CancellationToken token)
        {
            try
            {
                SvnPathSettings paths = SvnPathSettings.LoadFor(manager?.WorkingDir);
                string opDir = paths.GetOperationDir(manager.WorkingDir);
                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);
                return wc.BranchLabel(paths);
            }
            catch
            {
                return "unknown";
            }
        }

        static string Normalize(string url) =>
            (url ?? "").Trim().TrimEnd('/').ToLowerInvariant();

        static bool IsSvnErrorOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;
            string t = output.TrimStart();
            return t.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) ||
                   t.StartsWith("svn: W", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsAncestryError(Exception exception)
        {
            string message = exception?.Message ?? string.Empty;

            return message.IndexOf("ancestry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195012", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195014", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195016", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}