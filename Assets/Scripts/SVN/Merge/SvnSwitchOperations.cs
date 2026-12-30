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

        public static async Task<SvnSwitchPlan> PrepareSwitchAsync(
    SVNManager manager,
    string targetName,
    bool isTag,
    CancellationToken token)
        {
            var plan = new SvnSwitchPlan();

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

                SvnPathSettings paths = SvnPathSettings.LoadFor(manager.WorkingDir);
                if (paths == null)
                {
                    plan.Message = "Failed to load path settings for the working directory.";
                    return plan;
                }

                // Anchor is derived from svn info and repaired automatically.
                // A saved empty anchor no longer means "run on the container root".
                string opDir = await paths.ResolveOperationDirAsync(manager.WorkingDir, token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(opDir) || !Directory.Exists(opDir))
                {
                    plan.Message = $"Operation directory is not available: '{opDir}'.";
                    return plan;
                }

                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);
                if (wc == null)
                {
                    plan.Message = $"Could not read SVN working-copy info from '{opDir}'.";
                    return plan;
                }

                // Working copy is the source of truth for repository root.
                string repoRoot = !string.IsNullOrWhiteSpace(wc.RepoRoot)
                    ? wc.RepoRoot.Trim().TrimEnd('/')
                    : paths.RepoRootUrl?.Trim().TrimEnd('/');

                if (string.IsNullOrWhiteSpace(repoRoot))
                {
                    plan.Message = "Repository root URL is unknown.";
                    return plan;
                }

                paths.RepoRootUrl = repoRoot;
                plan.OpDir = opDir;
                plan.CurrentUrl = wc.Url;
                plan.CurrentLabel = wc.BranchLabel(paths);

                string repoPath = await ResolveSwitchTargetAsync(
                    opDir, paths, repoRoot, targetName, isTag, token).ConfigureAwait(false);

                string targetUrl = SvnLayoutResolver.BuildUrl(repoRoot, repoPath);

                plan.TargetRepoPath = repoPath;
                plan.TargetUrl = targetUrl;

                token.ThrowIfCancellationRequested();

                if (string.Equals(Normalize(targetUrl), Normalize(wc.Url), StringComparison.Ordinal))
                {
                    plan.Message = $"Already on '{targetName}'.";
                    return plan;
                }

                plan.Report = await SvnAncestryGate.ValidateAsync(
                    opDir, paths, repoPath, token).ConfigureAwait(false);

                plan.HasLocalChanges = await HasLocalModificationsAsync(opDir, token).ConfigureAwait(false);

                if (plan.Report == null)
                {
                    plan.Message = "Ancestry validation returned no report.";
                    return plan;
                }

                plan.Ok = plan.Report.Ok;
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
                plan.Message = ex.Message;
                return plan;
            }
            catch (Exception ex)
            {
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
                log("[Switch] No SVN manager available.");
                return false;
            }

            if (plan == null || !plan.Ok)
            {
                log($"[Switch] {plan?.Message ?? "No plan."}");
                return false;
            }

            token.ThrowIfCancellationRequested();

            log($"[Switch] Current: {plan.CurrentUrl} ({plan.CurrentLabel})");
            log($"[Switch] Target : {plan.TargetUrl}");
            log($"[Switch] Anchor : {plan.OpDir}");

            if (plan.HasLocalChanges)
            {
                if (autoShelve)
                {
                    var shelve = manager.GetModule<SVNShelve>();
                    if (shelve == null)
                    {
                        log("[Switch] Shelve module unavailable – local changes will be carried over by 'svn switch'.");
                    }
                    else
                    {
                        string shelfName =
                            $"AutoSwitch_{GetSafeShelfName(plan.CurrentLabel)}_To_{GetSafeShelfName(plan.TargetRepoPath)}_{DateTime.Now:yyyyMMdd_HHmmss}";

                        log($"[Switch] Local changes detected – creating shelf: {shelfName}");

                        bool shelveOk;
                        try
                        {
                            shelveOk = await shelve.Shelve(shelfName, requireCleanWorkingCopy: false)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            log($"[Switch] Shelve failed: {ex.Message}. Switch aborted, nothing was changed.");
                            return false;
                        }

                        token.ThrowIfCancellationRequested();

                        if (!shelveOk)
                        {
                            log("[Switch] Shelve failed. Switch aborted, nothing was changed.");
                            return false;
                        }

                        plan.ShelfName = shelfName;
                        log($"[Switch] Local changes saved as: {shelfName}");

                        bool stillDirty = await HasLocalModificationsAsync(plan.OpDir, token).ConfigureAwait(false);
                        if (stillDirty)
                        {
                            log($"[Switch] Working copy is still not clean after shelve. Aborting. Your changes are safe in shelf: {shelfName}");
                            return false;
                        }
                    }
                }
                else
                {
                    // Truthful: svn switch keeps uncommitted changes and merges them into the target.
                    log("[Switch] Working copy has uncommitted changes – 'svn switch' will carry them over to the target.");
                    log("[Switch] Nothing is lost; any conflicts are postponed for manual resolution.");
                }
            }

            // -q (--quiet): svn wypisuje tylko podsumowanie i konflikty, bez listy
            // kazdego pliku. Przy dziesiatkach tysiacy plikow pelna lista w jednym
            // stringu zawiesza TMP. Router i tak kieruje wpisy plikow wylacznie
            // do pliku loga.
            string args =
                $"switch -q {SvnMergeUrlResolver.EscapeSvnArg(plan.TargetUrl)} " +
                "--non-interactive --accept postpone";

            try
            {
                string output = await SvnRunner.RunAsync(args, plan.OpDir, true, token)
                    .ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                // Router: wpisy plikow -> tylko plik tekstowy; konflikty, bledy
                // i etapy ("Updated to revision N.") -> konsola + plik.
                SvnSwitchOutputRouter.RouteOutput(output, log);

                // 'switch' already brings the WC to HEAD of the target; this is a harmless safety net.
                try
                {
                    string updateOutput = await SvnRunner.RunAsync(
                        "update -q --non-interactive --accept postpone", plan.OpDir, true, token)
                        .ConfigureAwait(false);

                    SvnSwitchOutputRouter.RouteOutput(updateOutput, log);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception updateEx)
                {
                    log($"[Switch] Warning: post-switch update failed: {updateEx.Message}");
                }

                token.ThrowIfCancellationRequested();

                await RefreshBarAsync(manager, plan.OpDir, token, log).ConfigureAwait(false);

                try
                {
                    await manager.RefreshStatus().ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    log($"[Switch] Warning: status refresh failed: {ex.Message}");
                }

                log($"[Switch] Switched to '{plan.TargetRepoPath}'.");

                if (!string.IsNullOrWhiteSpace(plan.ShelfName))
                    log($"[Switch] Restore your previous changes from the Shelves panel: {plan.ShelfName}");

                return true;
            }
            catch (OperationCanceledException)
            {
                log("[Switch] Cancelled.");
                throw;
            }
            catch (Exception ex) when (IsAncestryError(ex))
            {
                string anchor = string.Empty;
                try { anchor = SvnPathSettings.LoadFor(manager.WorkingDir)?.WcAnchorLocalPath ?? string.Empty; }
                catch { }

                log($"[Switch] Ancestry rejected by SVN: {ex.Message}");
                log("[Switch] This is a path/history configuration problem, not something to bypass:");
                if (!string.IsNullOrEmpty(anchor))
                    log($"[Switch]  - WC anchor: '{anchor}'");
                log("[Switch]  - Target must share history with the WC (created via 'svn copy', not 'svn add')");
                log("[Switch]  - Check Settings > Path Settings and run ancestry validation");

                if (!string.IsNullOrWhiteSpace(plan.ShelfName))
                    log($"[Switch] Your local changes are SAFE in shelf: {plan.ShelfName}");

                return false;
            }
            catch (Exception ex)
            {
                log($"[Switch] Error: {ex.Message}");

                if (!string.IsNullOrWhiteSpace(plan.ShelfName))
                    log($"[Switch] Your local changes are SAFE in shelf: {plan.ShelfName}");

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
            log ??= _ => { };

            SvnSwitchPlan plan = await PrepareSwitchAsync(manager, targetName, isTag, token)
                .ConfigureAwait(false);

            if (!plan.Ok)
            {
                log($"[Switch] {plan.Message}");
                if (plan.Report != null)
                    SvnPathSettingsOperations.LogReport(plan.Report, log);
                return false;
            }

            if (plan.HasLocalChanges)
            {
                log("[Switch] WC has changes — shelve/commit first.");
                return false;
            }

            return await ExecuteSwitchAsync(manager, plan, token, log).ConfigureAwait(false);
        }

        private static async Task RefreshBarAsync(
            SVNManager manager, string opDir, CancellationToken token, Action<string> log)
        {
            var bar = manager.GetModule<SVNBar>();
            if (bar == null || manager.CurrentProject == null) return;

            try
            {
                var newSnapshot = await bar.BuildSnapshotAsync(
                    manager.CurrentProject,
                    opDir,
                    token,
                    scheduleHeavyData: false).ConfigureAwait(false);

                if (newSnapshot == null || !newSnapshot.IsValid) return;

                manager.CurrentSnapshot = newSnapshot;

                if (!TrySetBarStateIdle(bar))
                    log("[Switch] Warning: could not reset SVNBar state (no public API and '_state' field not found).");

                bar.RenderFromSnapshot(newSnapshot);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                log($"[Switch] Warning: failed to auto-update status bar: {ex.Message}");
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

            if (p.Contains("/"))
                return SvnLayoutResolver.ResolveSourceRepoPath(p, paths);

            var candidates = new List<string>();

            if (isTag)
            {
                candidates.Add($"{paths.TagsRepoPath}/{p}");
            }
            else
            {
                if (string.Equals(p, paths.TrunkPath, StringComparison.Ordinal))
                    candidates.Add(paths.TrunkRepoPath);

                candidates.Add($"{paths.BranchesRepoPath}/{p}");
                candidates.Add($"{paths.TagsRepoPath}/{p}");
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
                throw new SvnPathException(
                    $"Name '{name}' is ambiguous. Found in:\n" +
                    string.Join("\n", existing.Select(x => "  " + x)));

            throw new SvnPathException(
                $"Could not find '{name}' in the repository.\n\n" +
                $"Checked paths:\n{string.Join("\n", checkedPaths)}\n\n" +
                $"POSSIBLE CAUSES:\n" +
                $"1. Branch/tag with this exact name does not exist (click 'Refresh' in the Branch panel).\n" +
                $"2. Name is case-sensitive (e.g., 'new' vs 'New').\n" +
                $"3. The branch is nested (e.g., 'feature/New' instead of just 'New').\n" +
                $"4. Repository has a custom structure (check Settings > Path Settings).");
        }

        private static async Task<bool> RemotePathExistsAsync(
            string url, string opDir, CancellationToken token)
        {
            string output;
            try
            {
                // Trailing '@' clears peg-revision ambiguity if the URL contains '@'.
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
                // Network/auth/server failure must NOT be reported as "branch does not exist".
                throw new SvnPathException($"Could not query '{url}':\n{GetMessages(ex)}");
            }

            if (ContainsNotFoundCode(output))
                return false;

            if (IsSvnErrorOutput(output))
                throw new SvnPathException($"Could not query '{url}':\n{output.Trim()}");

            if (string.IsNullOrWhiteSpace(output))
                throw new SvnPathException($"SVN returned an empty response for '{url}'.");

            XDocument doc;
            try { doc = ParseXmlSafe(output); }
            catch (Exception ex) { throw new SvnPathException($"SVN info returned invalid XML for '{url}': {ex.Message}"); }

            XElement entry = doc.Root?.Element("entry");
            if (entry == null) return false;

            string kind = (string)entry.Attribute("kind");
            return string.IsNullOrEmpty(kind) || string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<bool> HasLocalModificationsAsync(string opDir, CancellationToken token)
        {
            string output;
            try
            {
                output = await SvnRunner.RunAsync(
                    "status --xml --non-interactive", opDir, false, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Fail closed: never assume "clean" when status could not be read.
                throw new SvnPathException($"Could not read working-copy status:\n{GetMessages(ex)}");
            }

            if (IsSvnErrorOutput(output))
                throw new SvnPathException($"Could not read working-copy status:\n{output.Trim()}");

            if (string.IsNullOrWhiteSpace(output))
                throw new SvnPathException("SVN status returned an empty response.");

            XDocument doc;
            try { doc = ParseXmlSafe(output); }
            catch (Exception ex) { throw new SvnPathException($"SVN status returned invalid XML: {ex.Message}"); }

            foreach (XElement entry in doc.Descendants("entry"))
            {
                XElement wcStatus = entry.Element("wc-status");
                if (wcStatus == null) continue;

                string item = ((string)wcStatus.Attribute("item") ?? "").Trim().ToLowerInvariant();
                string props = ((string)wcStatus.Attribute("props") ?? "").Trim().ToLowerInvariant();
                bool treeConflicted = string.Equals(
                    (string)wcStatus.Attribute("tree-conflicted"), "true", StringComparison.OrdinalIgnoreCase);

                if (treeConflicted) return true;

                if (props is "modified" or "conflicted") return true;

                // 'external' is managed by SVN itself; unversioned/ignored files survive a switch in place.
                if (item is "" or "normal" or "none" or "unversioned" or "ignored" or "external")
                    continue;

                return true;
            }

            return false;
        }

        public static async Task<string> GetCurrentBranchLabelAsync(
    SVNManager manager, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();

                if (manager == null || string.IsNullOrWhiteSpace(manager.WorkingDir))
                    return "unknown";

                SvnPathSettings paths = SvnPathSettings.LoadFor(manager.WorkingDir);
                if (paths == null) return "unknown";

                string opDir = await paths.ResolveOperationDirAsync(manager.WorkingDir, token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(opDir)) return "unknown";

                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);
                return wc?.BranchLabel(paths) ?? "unknown";
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return "unknown";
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
                XmlResolver = null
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
            return string.IsNullOrEmpty(safe) ? "unnamed" : safe;
        }

        // Only scheme + authority are case-insensitive. Repository paths ARE case-sensitive.
        private static string Normalize(string url)
        {
            string value = (url ?? "").Trim().TrimEnd('/');
            int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0) return value;

            int pathStart = value.IndexOf('/', schemeEnd + 3);
            if (pathStart < 0) return value.ToLowerInvariant();

            return value.Substring(0, pathStart).ToLowerInvariant() + value.Substring(pathStart);
        }

        private static bool IsSvnErrorOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;

            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("svn: warning:", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool ContainsNotFoundCode(string output) =>
            !string.IsNullOrWhiteSpace(output) &&
            (output.IndexOf("E160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
             output.IndexOf("W160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
             output.IndexOf("E200009", StringComparison.OrdinalIgnoreCase) >= 0);

        private static bool IsNotFoundException(Exception ex)
        {
            string message = GetMessages(ex);
            return message.IndexOf("E160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("W160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E200009", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetMessages(Exception exception)
        {
            var sb = new StringBuilder();
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(current.Message);
            }
            return sb.ToString();
        }

        private static bool IsAncestryError(Exception exception)
        {
            string message = GetMessages(exception);

            return message.IndexOf("ancestry", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195012", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195014", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E195016", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}