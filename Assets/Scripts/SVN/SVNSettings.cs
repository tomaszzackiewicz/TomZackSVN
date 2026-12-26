using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;

namespace SVN.Core
{
    public class SVNSettings : SVNBase
    {
        private int _processingFlag;

        public SVNSettings(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        private bool TryEnterProcessing()
        {
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1) return false;
            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        public void SafeFireAndForget(Func<Task> operation)
        {
            _ = FireAndForget(operation);
        }

        private async Task FireAndForget(Func<Task> operation)
        {
            try { await operation().ConfigureAwait(false); }
            catch (SvnPathException ex)
            {
                SVNLogBridge.LogLine($"<color=#FFAA00>Paths:</color> {ex.Message}");
                LogToBothPanels($"<color=#FFAA00>{ex.Message}</color>");
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogLine($"<color=#FFAA00>Settings error:</color> {ex.Message}");
            }
        }

        public void SaveRepoUrl() => SafeFireAndForget(SaveRepoUrlAsync);
        public void SaveSSHKeyPath() => SafeFireAndForget(SaveSSHKeyPathAsync);
        public void SaveMergeEditorPath() => SafeFireAndForget(SaveMergeEditorPathAsync);
        public void SaveWorkingDir() => SafeFireAndForget(SaveWorkingDirAsync);
        public void LoadSettings() => SafeFireAndForget(LoadSettingsAsync);
        public void SaveDiffToolPath() => SafeFireAndForget(SaveDiffToolPathAsync);
        public void SaveResolveToolPath() => SafeFireAndForget(SaveResolveToolPathAsync);
        public void SaveBlameToolPath() => SafeFireAndForget(SaveBlameToolPathAsync);

        // === Path Settings ===
        public void SavePaths() => SafeFireAndForget(SavePathsAsync);
        public void DetectPaths() => SafeFireAndForget(DetectPathsAsync);
        public void ValidateAncestry() => SafeFireAndForget(ValidateAncestryAsync);

        public void UpdateUIFromManager()
        {
            if (svnUI == null || svnManager == null) return;

            svnUI.SettingsMergeToolPathInput?.SetTextWithoutNotify(svnManager.MergeToolPath ?? "");
            svnUI.SettingsSshKeyPathInput?.SetTextWithoutNotify(svnManager.CurrentKey ?? "");
            svnUI.SettingsWorkingDirInput?.SetTextWithoutNotify(svnManager.WorkingDir ?? "");
            svnUI.SettingsRepoUrlInput?.SetTextWithoutNotify(svnManager.RepositoryUrl ?? "");

            svnUI.SettingsDiffToolPathInput?.SetTextWithoutNotify(svnManager.DiffToolPath ?? "");
            svnUI.SettingsResolveToolPathInput?.SetTextWithoutNotify(svnManager.ResolveToolPath ?? "");
            svnUI.SettingsBlameToolPathInput?.SetTextWithoutNotify(svnManager.BlameToolPath ?? "");

            // === Path Settings z wpisu aktualnego projektu ===
            SvnPathSettingsOperations.PushToUi(
                svnUI, SvnPathSettings.LoadFor(svnManager.WorkingDir));
        }

        private async Task SaveRepoUrlAsync()
        {
            string newUrl = svnUI?.SettingsRepoUrlInput?.text?.Trim() ?? "";
            if (string.IsNullOrEmpty(newUrl)) return;

            await UpdateProjectInJsonAsync(svnManager?.WorkingDir, p => p.repoUrl = newUrl).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_REPO_URL, newUrl);

            if (svnManager != null)
            {
                // === FIX: przez centrum — unieważnia cache filtrów RepoBrowsera
                // i synchronizuje wszystkie pola UI (Load/Checkout/Settings).
                UnityMainThreadDispatcher.Enqueue(() =>
                    svnManager.SynchronizeConnectionSettings(SVNManager.SettingsSource.None, url: newUrl));
            }

            SVNLogBridge.LogLine($"Saved repo url = '{newUrl}'");
        }

        private async Task SaveSSHKeyPathAsync()
        {
            string path = svnUI?.SettingsSshKeyPathInput?.text?.Trim() ?? "";

            await UpdateProjectInJsonAsync(svnManager?.WorkingDir, p => p.privateKeyPath = path).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_SSH_PATH, path);

            if (svnManager != null)
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                    svnManager.SynchronizeConnectionSettings(SVNManager.SettingsSource.None, key: path));
            }

            SVNLogBridge.LogLine($"Saved ssh key = '{path}'");
        }

        private async Task SaveMergeEditorPathAsync()
        {
            string newPath = svnUI?.SettingsMergeToolPathInput?.text?.Trim() ?? "";

            await UpdateProjectInJsonAsync(svnManager?.WorkingDir, p => p.mergeToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_TEXTEDITOR_TOOL, newPath);

            if (svnManager != null)
                svnManager.MergeToolPath = newPath;

            SVNLogBridge.LogLine($"Saved merge tool = '{newPath}'");
        }

        private async Task SaveDiffToolPathAsync()
        {
            string newPath = svnUI?.SettingsDiffToolPathInput?.text?.Trim() ?? "";

            await UpdateProjectInJsonAsync(svnManager?.WorkingDir, p => p.diffToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_DIFF_TOOL, newPath);

            if (svnManager != null)
                svnManager.DiffToolPath = newPath;

            SVNLogBridge.LogLine($"Saved diff tool = '{newPath}'");
        }

        private async Task SaveResolveToolPathAsync()
        {
            string newPath = svnUI?.SettingsResolveToolPathInput?.text?.Trim() ?? "";

            await UpdateProjectInJsonAsync(svnManager?.WorkingDir, p => p.resolveToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_RESOLVE_TOOL, newPath);

            if (svnManager != null)
                svnManager.ResolveToolPath = newPath;

            SVNLogBridge.LogLine($"Saved resolve tool = '{newPath}'");
        }

        private async Task SaveBlameToolPathAsync()
        {
            string newPath = svnUI?.SettingsBlameToolPathInput?.text?.Trim() ?? "";

            await UpdateProjectInJsonAsync(svnManager?.WorkingDir, p => p.blameToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_BLAME_TOOL, newPath);

            if (svnManager != null)
                svnManager.BlameToolPath = newPath;

            SVNLogBridge.LogLine($"Saved blame tool = '{newPath}'");
        }

        private async Task SavePathsAsync()
        {
            SvnPathSettings paths = SvnPathSettings.LoadFor(svnManager?.WorkingDir);

            if (!SvnPathSettingsOperations.TryPullFromUi(svnUI, paths, out string error))
            {
                LogToBothPanels($"<color=#FFAA00>[Paths]</color> {error}");
                LogToBothPanels("<color=#FFAA00>[Paths]</color> Please fix the fields above and try again.");
                return;
            }

            string workingDir = svnManager?.WorkingDir;

            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                try
                {
                    paths.GetOperationDir(workingDir);
                }
                catch (SvnPathException ex)
                {
                    LogToBothPanels($"<color=#FFAA00>[Paths]</color> {ex.Message}");
                    LogToBothPanels("<color=#FFAA00>[Paths]</color> Check the 'WC anchor' field — it must point to a valid subdirectory.");
                    return;
                }
            }

            await Task.Run(() => paths.SaveFor(workingDir)).ConfigureAwait(false);

            SvnPathSettings.InvalidateCache();

            LogToBothPanels("<color=green>[Paths]</color> Settings saved successfully.");
            LogToBothPanels($"<color=green>[Paths]</color> Repo root: {paths.RepoRootUrl}");
            LogToBothPanels($"<color=green>[Paths]</color> WC anchor: '{paths.WcAnchorLocalPath}' (empty = entire WC)");
            LogToBothPanels($"<color=green>[Paths]</color> Trunk: {paths.TrunkRepoPath}, Branches: {paths.BranchesRepoPath}, Tags: {paths.TagsRepoPath}");
            LogToBothPanels("<color=green>[Paths]</color> You can now use Switch and Merge operations.");
        }

        private async Task DetectPathsAsync()
        {
            if (!TryEnterProcessing())
            {
                LogToBothPanels("<color=yellow>[Paths]</color> Another operation is already in progress. Please wait.");
                return;
            }

            try
            {
                SvnPathSettings paths = SvnPathSettings.LoadFor(svnManager?.WorkingDir);

                if (!SvnPathSettingsOperations.TryPullFromUi(svnUI, paths, out string error))
                {
                    LogToBothPanels($"<color=#FFAA00>[Paths]</color> {error}");
                    LogToBothPanels("<color=#FFAA00>[Paths]</color> Please fix the fields above before running Detect.");
                    return;
                }

                string workingDir = svnManager?.WorkingDir;

                LogToBothPanels("<color=blue>[Detect]</color> Scanning working copy...");

                SvnPathDetectResult result = await SvnPathSettingsOperations
                    .DetectAsync(svnManager, paths, CancellationToken.None)
                    .ConfigureAwait(false);

                if (!result.Ok)
                {
                    LogToBothPanels($"<color=#FFAA00>[Detect]</color> {result.Message}");
                    LogToBothPanels("<color=#FFAA00>[Detect]</color> Please load a valid project first (Settings > Save Working Dir).");
                    return;
                }

                paths.RepoRootUrl = result.RepoRoot;

                await Task.Run(() => paths.SaveFor(workingDir)).ConfigureAwait(false);
                SvnPathSettings.InvalidateCache();

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    SvnPathSettingsOperations.PushToUi(svnUI, paths);

                    LogToBothPanels($"<color=green>[Detect]</color> Repository root detected:");
                    LogToBothPanels($"<color=green>[Detect]</color>   URL: {result.RepoRoot}");
                    LogToBothPanels($"<color=green>[Detect]</color>   Working copy: {result.RelativeUrl} @ r{result.Revision}");

                    if (result.IsContainerCheckout)
                    {
                        LogToBothPanels($"<color=#FFAA00>[Detect] WARNING:</color> Your working copy is at '{result.RelativeUrl}' (root/container).");
                        LogToBothPanels($"<color=#FFAA00>[Detect]</color> This will cause E195012 errors during Switch/Merge.");
                        LogToBothPanels($"<color=#FFAA00>[Detect] FIX:</color> Set 'WC anchor' field to '{paths.TrunkPath}' (or your trunk folder name).");
                        LogToBothPanels($"<color=#FFAA00>[Detect]</color> Then click 'Save paths' and retry your operation.");
                    }
                    else
                    {
                        LogToBothPanels($"<color=green>[Detect]</color> Working copy anchor is correct. Ready for Switch/Merge operations.");
                    }
                });
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task ValidateAncestryAsync()
        {
            if (!TryEnterProcessing())
            {
                LogToBothPanels("<color=yellow>[Paths]</color> Another operation is already in progress. Please wait.");
                return;
            }

            try
            {
                // === FIX: jeśli dropdown jest pusty, załaduj listę branchy
                if (svnUI?.MergeBranchesDropdown != null && svnUI.MergeBranchesDropdown.options.Count == 0)
                {
                    LogToBothPanels("<color=blue>[Validate]</color> Branch list is empty. Loading branches from server...");

                    var mergeModule = svnManager?.GetModule<SVNMerge>();
                    if (mergeModule != null)
                    {
                        try
                        {
                            string[] branches = await mergeModule.FetchAvailableBranches(true).ConfigureAwait(false);

                            UnityMainThreadDispatcher.Enqueue(() =>
                            {
                                if (svnUI?.MergeBranchesDropdown != null)
                                {
                                    var options = new System.Collections.Generic.List<string> { "trunk" };
                                    if (branches != null)
                                    {
                                        foreach (string b in branches)
                                        {
                                            string clean = b?.TrimEnd('/');
                                            if (!string.IsNullOrEmpty(clean) && !clean.Equals("trunk", StringComparison.OrdinalIgnoreCase))
                                                options.Add(clean);
                                        }
                                    }

                                    svnUI.MergeBranchesDropdown.ClearOptions();
                                    svnUI.MergeBranchesDropdown.AddOptions(options);
                                    svnUI.MergeBranchesDropdown.value = 0;

                                    if (svnUI.MergeSourceInput != null)
                                        svnUI.MergeSourceInput.text = "trunk";

                                    LogToBothPanels($"<color=green>[Validate]</color> Loaded {options.Count} branches.");
                                }
                            });

                            await Task.Delay(100).ConfigureAwait(false); // daj czas na UI update
                        }
                        catch (Exception ex)
                        {
                            LogToBothPanels($"<color=#FFAA00>[Validate]</color> Failed to load branches: {ex.Message}");
                        }
                    }
                }

                SvnPathSettings paths = SvnPathSettings.LoadFor(svnManager?.WorkingDir);

                if (!SvnPathSettingsOperations.TryPullFromUi(svnUI, paths, out string error))
                {
                    LogToBothPanels($"<color=#FFAA00>[Paths]</color> {error}");
                    return;
                }

                // 1. Próba 1: czytamy z pola tekstowego
                string source = svnUI?.MergeSourceInput?.text?.Trim() ?? "";

                // 2. Próba 2: jeśli puste, czytamy z dropdowna
                if (string.IsNullOrWhiteSpace(source) && svnUI?.MergeBranchesDropdown != null)
                {
                    int idx = svnUI.MergeBranchesDropdown.value;
                    if (idx >= 0 && idx < svnUI.MergeBranchesDropdown.options.Count)
                    {
                        source = svnUI.MergeBranchesDropdown.options[idx].text;
                        LogToBothPanels($"<color=blue>[Validate]</color> Source from dropdown: '{source}'");
                    }
                }

                // 3. Próba 3: jeśli nadal puste, użyj "trunk" jako fallback
                if (string.IsNullOrWhiteSpace(source))
                    source = "trunk";

                LogToBothPanels($"<color=blue>[Validate]</color> Final source: '{source}'");

                if (string.IsNullOrWhiteSpace(source))
                {
                    LogToBothPanels("<color=#FFAA00>[Validate]</color> No merge source specified.");
                    LogToBothPanels("<color=#FFAA00>[Validate]</color> Please enter a source in Merge > Source (e.g. 'trunk' or 'branches/New').");
                    return;
                }

                LogToBothPanels($"<color=blue>[Validate]</color> Checking ancestry between working copy and '{source}'...");

                SvnAncestryReport report = await SvnPathSettingsOperations
                    .ValidateAsync(svnManager, paths, source, CancellationToken.None)
                    .ConfigureAwait(false);

                paths.MergeSourcePath = source ?? "";
                string workingDir = svnManager?.WorkingDir;
                await Task.Run(() => paths.SaveFor(workingDir)).ConfigureAwait(false);

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    SvnPathSettingsOperations.LogReport(report, LogToBothPanels);

                    if (report.Ok)
                    {
                        LogToBothPanels("<color=green>[Validate] SUCCESS:</color> Ancestry check passed.");
                        LogToBothPanels("<color=green>[Validate]</color> You can safely perform Merge or Switch operations.");
                    }
                    else
                    {
                        LogToBothPanels("<color=#FF5555>[Validate] FAILED:</color> Ancestry check failed.");
                        LogToBothPanels("<color=#FFAA00>[Validate] FIX:</color> Run 'Detect from WC', then 'Save paths', then retry.");
                    }
                });
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task SaveWorkingDirAsync()
        {
            if (!TryEnterProcessing()) return;

            try
            {
                string newPath = svnUI?.SettingsWorkingDirInput?.text?.Trim().Replace("\\", "/") ?? "";
                if (string.IsNullOrWhiteSpace(newPath))
                {
                    SVNLogBridge.LogLine("<color=#FFAA00>Error:</color> Path is empty.");
                    return;
                }

                try { newPath = Path.GetFullPath(newPath).Replace("\\", "/"); }
                catch (Exception ex)
                {
                    SVNLogBridge.LogLine($"<color=#FFAA00>Error:</color> Invalid path: {ex.Message}");
                    return;
                }

                if (!Directory.Exists(newPath))
                {
                    SVNLogBridge.LogLine($"<color=#FFAA00>Error:</color> Directory does not exist: {newPath}");
                    return;
                }

                if (!Directory.Exists(Path.Combine(newPath, ".svn")))
                {
                    SVNLogBridge.LogLine("<color=#FFAA00>Error:</color> Not a valid SVN working copy.");
                    return;
                }

                string normalizedPath = newPath.TrimEnd('/');

                // === FIX (spójność nazewnictwa): nie generujemy tu nazwy na sztywno
                // z folderu — URL poznamy dopiero po LoadProject (jest w .svn).
                // Tworzymy wpis z fallbackiem; po udanym LoadProject zaktualizujemy
                // nazwę do "UrlName (folder)" — tym samym formatem co SVNLoad.
                SVNProject project = ProjectSettings.AddOrUpdateProject(normalizedPath, (p, created) =>
                {
                    if (created && string.IsNullOrWhiteSpace(p.projectName))
                        p.projectName = Path.GetFileName(newPath);   // tymczasowy fallback
                    p.lastOpened = DateTime.UtcNow;
                });

                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                bool loaded = await svnManager.LoadProject(project).ConfigureAwait(false);
                if (!loaded)
                {
                    SVNLogBridge.LogLine("<color=#FFAA00>Error:</color> Project could not be loaded (working copy invalid).");
                    return;
                }

                // === FIX (spójność nazewnictwa): po LoadProject svnManager.RepositoryUrl
                // zawiera URL z .svn. Ustawiamy auto-nazwę w tym samym formacie, co
                // SVNLoad.RegisterProjectInList. Tylko gdy user nie zrobił ręcznego Rename
                // (tzn. nazwa nadal == fallback z folderu).
                try
                {
                    string finalUrl = svnManager.RepositoryUrl ?? "";
                    string folderFallback = Path.GetFileName(newPath);

                    ProjectSettings.UpdateProject(normalizedPath, p =>
                    {
                        bool untouchedByUser =
                            string.Equals(p.projectName, folderFallback, StringComparison.Ordinal) ||
                            string.IsNullOrWhiteSpace(p.projectName);

                        if (untouchedByUser)
                        {
                            string auto = SVNProjectNaming.BuildDisplayName(finalUrl, normalizedPath);
                            if (!string.IsNullOrWhiteSpace(auto))
                                p.projectName = auto;
                        }
                    });
                }
                catch (Exception ex)
                {
                    SVNLogBridge.LogLine($"<color=yellow>[Settings]</color> Auto-name update skipped: {ex.Message}");
                }

                // === Path Settings: nowy projekt = inny wpis = odśwież cache i pola.
                SvnPathSettings.InvalidateCache();
                UnityMainThreadDispatcher.Enqueue(UpdateUIFromManager);

                SVNLogBridge.LogLine($"<color=green>Success:</color> Switched to project at {normalizedPath}");
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogLine($"<color=#FFAA00>Error:</color> {ex.Message}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task LoadSettingsAsync()
        {
            if (svnManager == null) return;

            string lastPath = PlayerPrefs.GetString("SVN_LastOpenedProjectPath", "");
            if (string.IsNullOrEmpty(lastPath)) return;

            List<SVNProject> projects = await Task.Run(() => ProjectSettings.LoadProjects()).ConfigureAwait(false);
            string normalizedLast = NormalizePath(lastPath);

            var current = projects.Find(p =>
                !string.IsNullOrEmpty(p.workingDir) &&
                string.Equals(NormalizePath(p.workingDir), normalizedLast, StringComparison.OrdinalIgnoreCase));

            if (current != null)
            {
                bool loaded = await svnManager.LoadProject(current).ConfigureAwait(false);
                if (!loaded)
                    SVNLogBridge.LogLine($"<color=#FFAA00>[Settings]</color> Last project '{current.projectName}' has no valid working copy — not loaded.");

                SvnPathSettings.InvalidateCache();
                UnityMainThreadDispatcher.Enqueue(UpdateUIFromManager);
            }
        }

        private static Task UpdateProjectInJsonAsync(string workingDir, Action<SVNProject> updateAction)
        {
            if (string.IsNullOrEmpty(workingDir) || updateAction == null) return Task.CompletedTask;

            return Task.Run(() =>
            {
                try
                {
                    if (!ProjectSettings.UpdateProject(workingDir, updateAction))
                        SVNLogBridge.LogLine("<color=yellow>[Settings] Project not found in list — change kept for this session only.</color>");
                }
                catch (Exception ex)
                {
                    SVNLogBridge.LogLine($"<color=#FFAA00>Settings save failed:</color> {ex.Message}");
                }
            });
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            return path.Replace("\\", "/").TrimEnd('/');
        }

        private void LogToBothPanels(string message)
        {
            if (svnUI == null) return;

            // Branch panel console
            if (svnUI.BranchTagConsoleText != null)
                SVNLogBridge.UpdateUIField(svnUI.BranchTagConsoleText, message, "BRANCH_TAG", append: true);

            // Merge panel console
            if (svnUI.MergeConsoleText != null)
                SVNLogBridge.UpdateUIField(svnUI.MergeConsoleText, message, "MERGE", append: true);
        }


    }
}