using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNSettings : SVNBase, IDisposable
    {
        private int _processingFlag;
        private int _ownsProcessing;
        private int _disposed;
        private CancellationTokenSource _operationCts;

        public SVNSettings(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            var cts = Interlocked.Exchange(ref _operationCts, null);
            if (cts != null)
                SVNShared.CancelAndDisposeLater(cts);

            GC.SuppressFinalize(this);
        }

        public void CancelOperation()
        {
            try
            {
                var cts = Volatile.Read(ref _operationCts);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
                LogToBothPanels("<color=#FFAA00>[Settings]</color> Cancellation requested...");
            }
            catch (ObjectDisposedException) { }
        }

        private CancellationToken AttachOperationCts()
        {
            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _operationCts, newCts);
            if (oldCts != null && !ReferenceEquals(oldCts, newCts))
                SVNShared.CancelAndDisposeLater(oldCts);
            return newCts.Token;
        }

        private void DetachOperationCts()
        {
            var cts = Interlocked.Exchange(ref _operationCts, null);
            if (cts != null)
                SVNShared.CancelAndDisposeLater(cts);
        }

        private bool TryEnterProcessing()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return false;
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1) return false;
            Interlocked.Exchange(ref _ownsProcessing, 1);
            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            if (Interlocked.Exchange(ref _ownsProcessing, 0) == 1)
                IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        public void SafeFireAndForget(Func<Task> operation)
        {
            if (operation == null || Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            _ = FireAndForget(operation);
        }

        private async Task FireAndForget(Func<Task> operation)
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogToBothPanels("<color=#FFAA00>[Settings]</color> Operation cancelled.");
            }
            catch (SvnPathException ex)
            {
                string safe = EscapeForTMP(ex.Message);
                LogBridgeLine($"<color=#FFAA00>Paths:</color> {safe}");
                LogToBothPanels($"<color=#FFAA00>{safe}</color>");
            }
            catch (Exception ex)
            {
                LogBridgeLine($"<color=#FFAA00>Settings error:</color> {EscapeForTMP(ex.Message)}");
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
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (svnUI == null || svnManager == null) return;

            void Apply()
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                svnUI.SettingsMergeToolPathInput?.SetTextWithoutNotify(svnManager.MergeToolPath ?? "");
                svnUI.SettingsSshKeyPathInput?.SetTextWithoutNotify(svnManager.CurrentKey ?? "");
                svnUI.SettingsWorkingDirInput?.SetTextWithoutNotify(svnManager.WorkingDir ?? "");
                svnUI.SettingsRepoUrlInput?.SetTextWithoutNotify(svnManager.RepositoryUrl ?? "");

                svnUI.SettingsDiffToolPathInput?.SetTextWithoutNotify(svnManager.DiffToolPath ?? "");
                svnUI.SettingsResolveToolPathInput?.SetTextWithoutNotify(svnManager.ResolveToolPath ?? "");
                svnUI.SettingsBlameToolPathInput?.SetTextWithoutNotify(svnManager.BlameToolPath ?? "");

                SvnPathSettingsOperations.PushToUi(
                    svnUI, SvnPathSettings.LoadFor(svnManager.WorkingDir));
            }

            if (UnityMainThreadDispatcher.IsMainThread) Apply();
            else UnityMainThreadDispatcher.Enqueue(Apply);
        }

        private async Task<T> RunOnMainThreadAsync<T>(Func<SVNUI, T> action, CancellationToken token = default)
        {
            if (svnUI == null) return default;
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown)
                throw new OperationCanceledException(token);

            if (UnityMainThreadDispatcher.IsMainThread)
                return action(svnUI);

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration reg = default;
            if (token.CanBeCanceled)
                reg = token.Register(() => tcs.TrySetCanceled(token));

            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown || token.IsCancellationRequested)
                    {
                        tcs.TrySetCanceled(token);
                        return;
                    }
                    try { tcs.TrySetResult(action(svnUI)); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });

                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                reg.Dispose();
            }
        }

        private Task<string> ReadInputOnMainThreadAsync(Func<SVNUI, string> getter, CancellationToken token = default)
            => RunOnMainThreadAsync(ui => getter(ui) ?? string.Empty, token);

        private async Task SaveRepoUrlAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string newUrl = (await ReadInputOnMainThreadAsync(ui => ui.SettingsRepoUrlInput?.text).ConfigureAwait(false)).Trim();
            if (string.IsNullOrEmpty(newUrl)) return;
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            await UpdateProjectInJsonAsync(workingDir, p => p.repoUrl = newUrl).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_REPO_URL, newUrl);

            var manager = svnManager;
            if (manager != null)
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
                    manager.SynchronizeConnectionSettings(SVNManager.SettingsSource.None, url: newUrl);
                });
            }

            LogBridgeLine($"Saved repo url = '{EscapeForTMP(newUrl)}'");
        }

        private async Task SaveSSHKeyPathAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string path = (await ReadInputOnMainThreadAsync(ui => ui.SettingsSshKeyPathInput?.text).ConfigureAwait(false)).Trim();
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            await UpdateProjectInJsonAsync(workingDir, p => p.privateKeyPath = path).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_SSH_PATH, path);

            var manager = svnManager;
            if (manager != null)
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
                    manager.SynchronizeConnectionSettings(SVNManager.SettingsSource.None, key: path);
                });
            }

            LogBridgeLine($"Saved ssh key = '{EscapeForTMP(path)}'");
        }

        private async Task SaveMergeEditorPathAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string newPath = (await ReadInputOnMainThreadAsync(ui => ui.SettingsMergeToolPathInput?.text).ConfigureAwait(false)).Trim();
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            await UpdateProjectInJsonAsync(workingDir, p => p.mergeToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_TEXTEDITOR_TOOL, newPath);

            var manager = svnManager;
            if (manager != null)
                manager.MergeToolPath = newPath;

            LogBridgeLine($"Saved merge tool = '{EscapeForTMP(newPath)}'");
        }

        private async Task SaveDiffToolPathAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string newPath = (await ReadInputOnMainThreadAsync(ui => ui.SettingsDiffToolPathInput?.text).ConfigureAwait(false)).Trim();
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            await UpdateProjectInJsonAsync(workingDir, p => p.diffToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_DIFF_TOOL, newPath);

            var manager = svnManager;
            if (manager != null)
                manager.DiffToolPath = newPath;

            LogBridgeLine($"Saved diff tool = '{EscapeForTMP(newPath)}'");
        }

        private async Task SaveResolveToolPathAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string newPath = (await ReadInputOnMainThreadAsync(ui => ui.SettingsResolveToolPathInput?.text).ConfigureAwait(false)).Trim();
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            await UpdateProjectInJsonAsync(workingDir, p => p.resolveToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_RESOLVE_TOOL, newPath);

            var manager = svnManager;
            if (manager != null)
                manager.ResolveToolPath = newPath;

            LogBridgeLine($"Saved resolve tool = '{EscapeForTMP(newPath)}'");
        }

        private async Task SaveBlameToolPathAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string newPath = (await ReadInputOnMainThreadAsync(ui => ui.SettingsBlameToolPathInput?.text).ConfigureAwait(false)).Trim();
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            await UpdateProjectInJsonAsync(workingDir, p => p.blameToolPath = newPath).ConfigureAwait(false);
            SVNPrefs.SetString(SVNManager.KEY_BLAME_TOOL, newPath);

            var manager = svnManager;
            if (manager != null)
                manager.BlameToolPath = newPath;

            LogBridgeLine($"Saved blame tool = '{EscapeForTMP(newPath)}'");
        }

        private async Task SavePathsAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string workingDir = svnManager?.WorkingDir;
            SvnPathSettings paths = SvnPathSettings.LoadFor(workingDir);

            string pullError = null;
            bool pulled = await RunOnMainThreadAsync(ui =>
                SvnPathSettingsOperations.TryPullFromUi(ui, paths, out pullError)).ConfigureAwait(false);

            if (!pulled)
            {
                LogToBothPanels($"<color=#FFAA00>[Paths]</color> {EscapeForTMP(pullError)}");
                LogToBothPanels("<color=#FFAA00>[Paths]</color> Please fix the fields above and try again.");
                return;
            }

            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                try
                {
                    paths.GetOperationDir(workingDir);
                }
                catch (SvnPathException ex)
                {
                    LogToBothPanels($"<color=#FFAA00>[Paths]</color> {EscapeForTMP(ex.Message)}");
                    LogToBothPanels("<color=#FFAA00>[Paths]</color> Check the 'WC anchor' field — it must point to a valid subdirectory.");
                    return;
                }
            }

            await Task.Run(() => paths.SaveFor(workingDir)).ConfigureAwait(false);
            SvnPathSettings.InvalidateCache();

            LogToBothPanels("<color=green>[Paths]</color> Settings saved successfully.");
            LogToBothPanels($"<color=green>[Paths]</color> Repo root: {EscapeForTMP(paths.RepoRootUrl)}");
            LogToBothPanels($"<color=green>[Paths]</color> WC anchor: '{EscapeForTMP(paths.WcAnchorLocalPath)}' (empty = entire WC)");
            LogToBothPanels($"<color=green>[Paths]</color> Trunk: {EscapeForTMP(paths.TrunkRepoPath)}, Branches: {EscapeForTMP(paths.BranchesRepoPath)}, Tags: {EscapeForTMP(paths.TagsRepoPath)}");
            LogToBothPanels("<color=green>[Paths]</color> You can now use Switch and Merge operations.");
        }

        private async Task DetectPathsAsync()
        {
            if (!TryEnterProcessing())
            {
                LogToBothPanels("<color=yellow>[Paths]</color> Another operation is already in progress. Please wait.");
                return;
            }

            CancellationToken token = AttachOperationCts();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                SvnPathSettings paths = SvnPathSettings.LoadFor(workingDir);

                string pullError = null;
                bool pulled = await RunOnMainThreadAsync(ui =>
                    SvnPathSettingsOperations.TryPullFromUi(ui, paths, out pullError), token).ConfigureAwait(false);

                if (!pulled)
                {
                    LogToBothPanels($"<color=#FFAA00>[Paths]</color> {EscapeForTMP(pullError)}");
                    LogToBothPanels("<color=#FFAA00>[Paths]</color> Please fix the fields above before running Detect.");
                    return;
                }

                token.ThrowIfCancellationRequested();
                LogToBothPanels("<color=blue>[Detect]</color> Scanning working copy...");

                SvnPathDetectResult result = await SvnPathSettingsOperations
                    .DetectAsync(svnManager, paths, token)
                    .ConfigureAwait(false);

                if (!result.Ok)
                {
                    LogToBothPanels($"<color=#FFAA00>[Detect]</color> {EscapeForTMP(result.Message)}");
                    LogToBothPanels("<color=#FFAA00>[Detect]</color> Please load a valid project first (Settings > Save Working Dir).");
                    return;
                }

                paths.RepoRootUrl = result.RepoRoot;

                token.ThrowIfCancellationRequested();
                await Task.Run(() => paths.SaveFor(workingDir), token).ConfigureAwait(false);
                SvnPathSettings.InvalidateCache();

                await RunOnMainThreadAsync(ui =>
                {
                    SvnPathSettingsOperations.PushToUi(ui, paths);

                    LogToBothPanels("<color=green>[Detect]</color> Repository root detected:");
                    LogToBothPanels($"<color=green>[Detect]</color>   URL: {EscapeForTMP(result.RepoRoot)}");
                    LogToBothPanels($"<color=green>[Detect]</color>   Working copy: {EscapeForTMP(result.RelativeUrl)} @ r{result.Revision}");

                    if (result.IsContainerCheckout)
                    {
                        LogToBothPanels($"<color=#FFAA00>[Detect] WARNING:</color> Your working copy is at '{EscapeForTMP(result.RelativeUrl)}' (root/container).");
                        LogToBothPanels("<color=#FFAA00>[Detect]</color> This will cause E195012 errors during Switch/Merge.");
                        LogToBothPanels($"<color=#FFAA00>[Detect] FIX:</color> Set 'WC anchor' field to '{EscapeForTMP(paths.TrunkPath)}' (or your trunk folder name).");
                        LogToBothPanels("<color=#FFAA00>[Detect]</color> Then click 'Save paths' and retry your operation.");
                    }
                    else
                    {
                        LogToBothPanels("<color=green>[Detect]</color> Working copy anchor is correct. Ready for Switch/Merge operations.");
                    }
                    return true;
                }, token).ConfigureAwait(false);
            }
            finally
            {
                DetachOperationCts();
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

            CancellationToken token = AttachOperationCts();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                SvnPathSettings paths = SvnPathSettings.LoadFor(workingDir);

                string pullError = null;
                bool pulled = await RunOnMainThreadAsync(ui =>
                    SvnPathSettingsOperations.TryPullFromUi(ui, paths, out pullError), token).ConfigureAwait(false);

                if (!pulled)
                {
                    LogToBothPanels($"<color=#FFAA00>[Paths]</color> {EscapeForTMP(pullError)}");
                    return;
                }

                bool dropdownEmpty = await RunOnMainThreadAsync(ui =>
                    ui.MergeBranchesDropdown != null && ui.MergeBranchesDropdown.options.Count == 0, token).ConfigureAwait(false);

                if (dropdownEmpty)
                {
                    LogToBothPanels("<color=blue>[Validate]</color> Branch list is empty. Loading branches from server...");

                    var mergeModule = svnManager?.GetModule<SVNMerge>();
                    if (mergeModule != null)
                    {
                        try
                        {
                            string[] branches = await mergeModule.FetchAvailableBranches(true).ConfigureAwait(false);

                            await RunOnMainThreadAsync(ui =>
                            {
                                if (ui.MergeBranchesDropdown != null)
                                {
                                    var options = new List<string> { "trunk" };
                                    if (branches != null)
                                    {
                                        foreach (string b in branches)
                                        {
                                            string clean = b?.TrimEnd('/');
                                            if (!string.IsNullOrEmpty(clean) && !clean.Equals("trunk", StringComparison.OrdinalIgnoreCase))
                                                options.Add(clean);
                                        }
                                    }

                                    ui.MergeBranchesDropdown.ClearOptions();
                                    ui.MergeBranchesDropdown.AddOptions(options);

                                    // Odtworz zapisany source, NIE wymuszaj trunk.
                                    string saved = NormalizeSourceOption(paths.MergeSourcePath);
                                    int idx = options.FindIndex(o =>
                                        string.Equals(NormalizeSourceOption(o), saved, StringComparison.OrdinalIgnoreCase));

                                    ui.MergeBranchesDropdown.value = idx >= 0 ? idx : 0;

                                    if (idx >= 0 && ui.MergeSourceInput != null)
                                        ui.MergeSourceInput.text = options[idx];

                                    LogToBothPanels($"<color=green>[Validate]</color> Loaded {options.Count} branches.");
                                }
                                return true;
                            }, token).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            LogToBothPanels($"<color=#FFAA00>[Validate]</color> Failed to load branches: {EscapeForTMP(ex.Message)}");
                        }
                    }
                }

                string source = await RunOnMainThreadAsync(ui =>
                {
                    string src = ui.MergeSourceInput?.text?.Trim() ?? "";
                    if (string.IsNullOrWhiteSpace(src) && ui.MergeBranchesDropdown != null)
                    {
                        int idx = ui.MergeBranchesDropdown.value;
                        if (idx >= 0 && idx < ui.MergeBranchesDropdown.options.Count)
                        {
                            src = ui.MergeBranchesDropdown.options[idx].text;
                            LogToBothPanels($"<color=blue>[Validate]</color> Source from dropdown: '{EscapeForTMP(src)}'");
                        }
                    }
                    return src;
                }, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(source))
                    source = paths.MergeSourcePath?.Trim() ?? "";

                if (string.IsNullOrWhiteSpace(source))
                {
                    LogToBothPanels("<color=#FFAA00>[Validate]</color> Select a merge source first (Merge > Source).");
                    return;
                }

                LogToBothPanels($"<color=blue>[Validate]</color> Final source: '{EscapeForTMP(source)}'");
                LogToBothPanels($"<color=blue>[Validate]</color> Checking ancestry between working copy and '{EscapeForTMP(source)}'...");

                SvnAncestryReport report = await SvnPathSettingsOperations
                    .ValidateAsync(svnManager, paths, source, token)
                    .ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                // Zapisuj source tylko po udanej walidacji innego patha niz WC,
                // zeby trunk nie nadpisywal zapisanego brancha.
                if (report.Ok && !report.SamePath)
                {
                    paths.MergeSourcePath = source;
                    await Task.Run(() => paths.SaveFor(workingDir), token).ConfigureAwait(false);
                }

                await RunOnMainThreadAsync(ui =>
                {
                    SvnPathSettingsOperations.LogReport(report, LogToBothPanels);

                    if (report.SamePath)
                    {
                        LogToBothPanels("<color=#FFAA00>[Validate]</color> Source is the same path as the working copy. Nothing to merge or switch.");
                        LogToBothPanels("<color=#FFAA00>[Validate]</color> Pick a branch, for example Asuka, to validate merge ancestry.");
                    }
                    else if (report.Ok)
                    {
                        LogToBothPanels("<color=green>[Validate] SUCCESS:</color> Ancestry check passed.");
                        LogToBothPanels("<color=green>[Validate]</color> You can safely perform Merge or Switch operations.");
                    }
                    else
                    {
                        LogToBothPanels("<color=#991B1B>[Validate] FAILED:</color> Ancestry check failed.");
                        LogToBothPanels("<color=#FFAA00>[Validate] FIX:</color> Run 'Detect from WC', then 'Save paths', then retry.");
                    }
                    return true;
                }, token).ConfigureAwait(false);
            }
            finally
            {
                DetachOperationCts();
                ExitProcessing();
            }
        }

        private static string NormalizeSourceOption(string value)
        {
            string v = (value ?? string.Empty).Trim().Trim('/');
            if (v.StartsWith("branches/", StringComparison.OrdinalIgnoreCase))
                v = v.Substring("branches/".Length);
            return v;
        }

        private async Task SaveWorkingDirAsync()
		{
			if (!TryEnterProcessing()) return;

			CancellationToken token = AttachOperationCts();

			try
			{
				string newPath = (await ReadInputOnMainThreadAsync(ui => ui.SettingsWorkingDirInput?.text, token).ConfigureAwait(false)).Trim().Replace("\\", "/");
				if (string.IsNullOrWhiteSpace(newPath))
				{
					LogBridgeLine("<color=#FFAA00>Error:</color> Path is empty.");
					return;
				}

				try { newPath = Path.GetFullPath(newPath).Replace("\\", "/"); }
				catch (Exception ex)
				{
					LogBridgeLine($"<color=#FFAA00>Error:</color> Invalid path: {EscapeForTMP(ex.Message)}");
					return;
				}

				if (!Directory.Exists(newPath))
				{
					LogBridgeLine($"<color=#FFAA00>Error:</color> Directory does not exist: {EscapeForTMP(newPath)}");
					return;
				}

				if (!Directory.Exists(Path.Combine(newPath, ".svn")))
				{
					LogBridgeLine("<color=#FFAA00>Error:</color> Not a valid SVN working copy.");
					return;
				}

				string normalizedPath = newPath.TrimEnd('/');

				SVNProject project = ProjectSettings.AddOrUpdateProject(normalizedPath, (p, created) =>
				{
					if (created && string.IsNullOrWhiteSpace(p.projectName))
						p.projectName = Path.GetFileName(newPath);
					p.lastOpened = DateTime.UtcNow;
				});

				var manager = svnManager;
				if (manager == null) return;

				token.ThrowIfCancellationRequested();
				await manager.CancelBackgroundTasksAsync().ConfigureAwait(false);

				token.ThrowIfCancellationRequested();
				bool loaded = await manager.LoadProject(project).ConfigureAwait(false);
				if (!loaded)
				{
					LogBridgeLine("<color=#FFAA00>Error:</color> Project could not be loaded (working copy invalid).");
					return;
				}

				if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

				try
				{
					string finalUrl = manager.RepositoryUrl ?? "";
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
					LogBridgeLine($"<color=yellow>[Settings]</color> Auto-name update skipped: {EscapeForTMP(ex.Message)}");
				}

				SvnPathSettings.InvalidateCache();
				UnityMainThreadDispatcher.Enqueue(UpdateUIFromManager);

				// === AUTO-DETECT Path Settings po zmianie Working Dir ===
				try
				{
					AutoDetectPathsAfterProjectLoad();
				}
				catch { }

				LogBridgeLine($"<color=green>Success:</color> Switched to project at {EscapeForTMP(normalizedPath)}");
			}
			catch (Exception ex)
			{
				LogBridgeLine($"<color=#FFAA00>Error:</color> {EscapeForTMP(ex.Message)}");
			}
			finally
			{
				DetachOperationCts();
				ExitProcessing();
			}
		}

		private async Task LoadSettingsAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            var manager = svnManager;
            if (manager == null) return;

            string lastPath = await RunOnMainThreadAsync(ui =>
            {
                string p = SVNPrefs.GetString("SVN_LastOpenedProjectPath", "");
                if (string.IsNullOrEmpty(p))
                {
                    try { p = PlayerPrefs.GetString("SVN_LastOpenedProjectPath", ""); }
                    catch { p = ""; }
                }
                return p;
            }).ConfigureAwait(false);

            if (string.IsNullOrEmpty(lastPath)) return;

            List<SVNProject> projects = await Task.Run(() => ProjectSettings.LoadProjects()).ConfigureAwait(false);
            string normalizedLast = NormalizePath(lastPath);

            var current = projects.Find(p =>
                !string.IsNullOrEmpty(p.workingDir) &&
                string.Equals(NormalizePath(p.workingDir), normalizedLast, StringComparison.OrdinalIgnoreCase));

            if (current != null)
            {
                bool loaded = await manager.LoadProject(current).ConfigureAwait(false);
                if (!loaded)
                    LogBridgeLine($"<color=#FFAA00>[Settings]</color> Last project '{EscapeForTMP(current.projectName)}' has no valid working copy — not loaded.");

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
                        LogBridgeLine("<color=yellow>[Settings] Project not found in list — change kept for this session only.</color>");
                }
                catch (Exception ex)
                {
                    LogBridgeLine($"<color=#FFAA00>Settings save failed:</color> {EscapeForTMP(ex.Message)}");
                }
            });
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            return path.Replace("\\", "/").TrimEnd('/');
        }

        private static void LogBridgeLine(string message)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrWhiteSpace(message)) return;
            SVNLogBridge.LogLine(message);
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private void LogToBothPanels(string message)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown || svnUI == null) return;

            void Write()
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown || svnUI == null) return;

                if (svnUI.BranchTagConsoleText != null)
                    SVNLogBridge.UpdateUIField(svnUI.BranchTagConsoleText, message, "BRANCH_TAG", append: true);

                if (svnUI.MergeConsoleText != null)
                    SVNLogBridge.UpdateUIField(svnUI.MergeConsoleText, message, "MERGE", append: true);
            }

            if (UnityMainThreadDispatcher.IsMainThread) Write();
            else UnityMainThreadDispatcher.Enqueue(Write);
        }

		/// <summary>
		/// Automatyczna detekcja ścieżek po załadowaniu / zmianie projektu.
		/// Nie wymaga, żeby pola UI były już poprawnie wypełnione.
		/// </summary>
		public void AutoDetectPathsAfterProjectLoad() => SafeFireAndForget(AutoDetectPathsAfterProjectLoadAsync);

		private async Task AutoDetectPathsAfterProjectLoadAsync()
		{
			if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

			if (!TryEnterProcessing())
			{
				// Inna operacja już trwa – nie blokujemy, po prostu pomijamy auto-detect
				return;
			}

			CancellationToken token = AttachOperationCts();

			try
			{
				string workingDir = svnManager?.WorkingDir;
				if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
					return;

				SvnPathSettings paths = SvnPathSettings.LoadFor(workingDir);

				// Próbujemy zaciągnąć z UI (jeśli pola są wypełnione) – ale nie przerywamy, gdy się nie uda
				string pullError = null;
				await RunOnMainThreadAsync(ui =>
				{
					SvnPathSettingsOperations.TryPullFromUi(ui, paths, out pullError);
					return true;
				}, token).ConfigureAwait(false);

				token.ThrowIfCancellationRequested();
				LogToBothPanels("<color=blue>[Auto-Detect]</color> Scanning working copy after project load...");

				SvnPathDetectResult result = await SvnPathSettingsOperations
					.DetectAsync(svnManager, paths, token)
					.ConfigureAwait(false);

				if (!result.Ok)
				{
					LogToBothPanels($"<color=#FFAA00>[Auto-Detect]</color> {EscapeForTMP(result.Message)}");
					return;
				}

				paths.RepoRootUrl = result.RepoRoot;

				token.ThrowIfCancellationRequested();
				await Task.Run(() => paths.SaveFor(workingDir), token).ConfigureAwait(false);
				SvnPathSettings.InvalidateCache();

				await RunOnMainThreadAsync(ui =>
				{
					SvnPathSettingsOperations.PushToUi(ui, paths);

					LogToBothPanels("<color=green>[Auto-Detect]</color> Path settings updated automatically.");
					LogToBothPanels($"<color=green>[Auto-Detect]</color> Repo root: {EscapeForTMP(result.RepoRoot)}");
					LogToBothPanels($"<color=green>[Auto-Detect]</color> WC: {EscapeForTMP(result.RelativeUrl)} @ r{result.Revision}");

					if (result.IsContainerCheckout)
					{
						LogToBothPanels($"<color=#FFAA00>[Auto-Detect] WARNING:</color> Working copy is at container level ('{EscapeForTMP(result.RelativeUrl)}').");
						LogToBothPanels($"<color=#FFAA00>[Auto-Detect] FIX:</color> Set WC anchor to '{EscapeForTMP(paths.TrunkPath)}' and Save paths.");
					}
					return true;
				}, token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				// cicho
			}
			catch (Exception ex)
			{
				LogToBothPanels($"<color=#FFAA00>[Auto-Detect]</color> Failed: {EscapeForTMP(ex.Message)}");
			}
			finally
			{
				DetachOperationCts();
				ExitProcessing();
			}
		}
	}
}
