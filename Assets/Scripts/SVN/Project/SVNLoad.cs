using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNLoad : SVNBase, IDisposable
    {
        private int _isBusy = 0;
        private int _disposed = 0;
        private CancellationTokenSource _loadCts;
        private ProjectSelectionPanel _cachedSelectionPanel;

        public SVNLoad(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        public void LoadRepoPathAndRefresh()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (Interlocked.CompareExchange(ref _isBusy, 1, 0) == 1)
            {
                LogLineSafe("<color=#8B0000>>Another operation is running. Please wait.</color>");
                return;
            }

            string path = string.Empty;
            string manualUrl = string.Empty;
            string keyPath = string.Empty;

            try
            {
                if (svnUI != null)
                {
                    if (svnUI.LoadDestFolderInput != null)
                        path = svnUI.LoadDestFolderInput.text.Trim();

                    if (svnUI.LoadRepoUrlInput != null)
                        manualUrl = svnUI.LoadRepoUrlInput.text.Trim();

                    if (svnUI.LoadPrivateKeyInput != null && !string.IsNullOrWhiteSpace(svnUI.LoadPrivateKeyInput.text))
                        keyPath = svnUI.LoadPrivateKeyInput.text.Trim();
                    else if (svnUI.SettingsSshKeyPathInput != null && !string.IsNullOrWhiteSpace(svnUI.SettingsSshKeyPathInput.text))
                        keyPath = svnUI.SettingsSshKeyPathInput.text.Trim();
                }

                if (string.IsNullOrWhiteSpace(keyPath))
                    keyPath = SvnRunner.KeyPath ?? string.Empty;
            }
            catch
            {
                Interlocked.Exchange(ref _isBusy, 0);
                return;
            }

            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _loadCts, newCts);
            ScheduleCancelAndDispose(oldCts);

            var token = newCts.Token;

            _ = LoadRepoPathAndRefreshAsync(path, manualUrl, keyPath, token).ContinueWith(t =>
            {
                Interlocked.Exchange(ref _isBusy, 0);

                var currentCts = Interlocked.CompareExchange(ref _loadCts, null, newCts);
                if (ReferenceEquals(currentCts, newCts))
                    ScheduleCancelAndDispose(newCts);

                if (t.IsFaulted && !SVNLogBridge.IsShuttingDown)
                {
                    var baseEx = t.Exception?.GetBaseException();
                    if (baseEx is not OperationCanceledException)
                    {
                        EnqueueOnMainThread(() =>
                            LogErrorSafe($"[SVNLoad] Operation failed: {baseEx?.Message ?? "Unknown"}"));
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        private async Task LoadRepoPathAndRefreshAsync(string path, string manualUrl, string keyPath, CancellationToken token)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                LogLineSafe("<color=#FFAA00>Error:</color> Invalid destination path!");
                return;
            }

            if (!string.IsNullOrEmpty(manualUrl) && !IsValidSvnUrl(manualUrl))
            {
                LogLineSafe("<color=#FFAA00>Error:</color> Invalid SVN URL. Expected svn://, svn+ssh://, http:// or https://.");
                return;
            }

            LogLineSafe($"<b>Processing path:</b> <color=green>{path}</color>", append: false);

            try
            {
                token.ThrowIfCancellationRequested();

                string normalizedPath = path.Replace('\\', '/').TrimEnd('/');

                EnqueueOnMainThread(() =>
                {
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
                    if (svnUI?.LoadDestFolderInput != null)
                        svnUI.LoadDestFolderInput.SetTextWithoutNotify(normalizedPath);
                });

                bool hasSvnFolder = Directory.Exists(Path.Combine(normalizedPath, ".svn"));

                if (!hasSvnFolder && string.IsNullOrWhiteSpace(manualUrl))
                {
                    LogLineSafe("<color=#FFAA00>Error:</color> Path is not a repository and no URL provided!");
                    return;
                }

                if (!hasSvnFolder)
                {
                    bool isFolderEmpty = false;
                    try
                    {
                        using var enumerator = Directory.EnumerateFileSystemEntries(normalizedPath).GetEnumerator();
                        isFolderEmpty = !enumerator.MoveNext();
                    }
                    catch (Exception ex)
                    {
                        LogLineSafe($"<color=#8B0000>>Warning:</color> Cannot read directory: {ex.Message}");
                        isFolderEmpty = false;
                    }

                    string forceFlag = isFolderEmpty ? string.Empty : " --force";
                    if (!isFolderEmpty)
                        LogLineSafe("<color=#8B0000>>Note:</color> Folder not empty. Merging with existing files...");

                    LogLineSafe("<color=yellow>Starting Checkout...</color>");
                    await SvnRunner.RunAsync($"checkout \"{manualUrl}\" .{forceFlag}", normalizedPath, token: token).ConfigureAwait(false);
                    LogLineSafe("<color=green>Checkout completed!</color>");
                }
                else if (string.IsNullOrWhiteSpace(manualUrl))
                {
                    if (svnManager != null)
                        await svnManager.RefreshRepositoryInfo().ConfigureAwait(false);
                }
                else
                {
                    LogLineSafe(
                        $"<color=#88CCFF>[SVNLoad]</color> Using user-provided URL (ignoring working-copy metadata): {manualUrl}");
                }

                token.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                string urlForProject = !string.IsNullOrWhiteSpace(manualUrl)
                    ? manualUrl
                    : (svnManager?.RepositoryUrl ?? string.Empty);

                string urlSnapshot = urlForProject;
                string keySnapshot = keyPath;

                string displayName = SVNProjectNaming.BuildDisplayName(urlForProject, normalizedPath);
                if (string.IsNullOrWhiteSpace(displayName))
                    displayName = Path.GetFileName(normalizedPath);

                var project = new SVNProject
                {
                    projectName = displayName,
                    repoUrl = urlForProject,
                    workingDir = normalizedPath,
                    privateKeyPath = keySnapshot
                };

                bool loaded = svnManager != null && await svnManager.LoadProject(project).ConfigureAwait(false);
                if (!loaded)
                {
                    LogLineSafe("<color=#FFAA00>Error:</color> Project could not be loaded (working copy invalid).");
                    return;
                }

                SvnRunner.KeyPath = keySnapshot;

                // === AUTO-DETECT Path Settings po załadowaniu projektu ===
                try
                {
                    var settingsModule = svnManager?.GetModule<SVNSettings>();
                    if (settingsModule != null)
                    {
                        LogLineSafe("<color=blue>[SVNLoad]</color> Auto-detecting path settings...");
                        settingsModule.AutoDetectPathsAfterProjectLoad();
                    }
                }
                catch (Exception autoEx)
                {
                    LogLineSafe($"<color=#FFAA00>[SVNLoad]</color> Auto-detect skipped: {autoEx.Message}");
                }

                EnqueueOnMainThread(() =>
                {
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                    if (svnUI?.TreeDisplay != null)
                        SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "<i>Loading changes...</i>", "TREE", append: false);

                    RegisterProjectInList(normalizedPath, keySnapshot, urlSnapshot);

                    if (_cachedSelectionPanel == null)
                    {
                        _cachedSelectionPanel = UnityEngine.Object.FindAnyObjectByType<ProjectSelectionPanel>(
                            FindObjectsInactive.Exclude);
                    }

                    _cachedSelectionPanel?.RefreshList();

                    if (svnUI?.LoadRepoUrlInput != null)
                        svnUI.LoadRepoUrlInput.SetTextWithoutNotify(urlSnapshot);
                });

                LogLineSafe("<color=green>SUCCESS:</color> System synchronized.");

                try
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                    if (svnManager != null && Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                        await svnManager.RefreshStatus(force: true).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception refreshEx)
                {
                    LogErrorSafe($"[SVNLoad] Post-load refresh failed: {refreshEx.Message}");
                }

                if (svnManager?.PanelHandler != null)
                {
                    await Task.Delay(300, token).ConfigureAwait(false);
                    EnqueueOnMainThread(() =>
                    {
                        if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                            svnManager?.PanelHandler?.Button_CloseLoad();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                LogLineSafe("<color=#8B0000>>[SVNLoad] Operation canceled.</color>");
            }
            catch (Exception ex)
            {
                LogOutputSafe($"<color=#FFAA00>Operation Failed:</color> {ex.Message}");
                LogErrorOutputSafe($"[SVN] Load Error: {ex}");
            }
        }

        private void RegisterProjectInList(string path, string key, string url)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            ProjectSettings.AddOrUpdateProject(path, (p, created) =>
            {
                if (created)
                {
                    string auto = SVNProjectNaming.BuildDisplayName(url, path);
                    if (!string.IsNullOrWhiteSpace(auto))
                        p.projectName = auto;
                }

                p.repoUrl = url;
                p.privateKeyPath = key;
                p.lastOpened = DateTime.UtcNow;
            });

            string normalizedPath = path.Replace('\\', '/').TrimEnd('/');
            try
            {
                PlayerPrefs.SetString("SVN_LastOpenedProjectPath", normalizedPath);
                PlayerPrefs.Save();
            }
            catch { }
        }

        public void UpdateUIFromManager()
        {
            if (svnManager == null || Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            EnqueueOnMainThread(() =>
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown || svnUI == null) return;

                if (svnUI.LoadRepoUrlInput != null)
                    svnUI.LoadRepoUrlInput.SetTextWithoutNotify(svnManager.RepositoryUrl ?? string.Empty);

                if (svnUI.LoadDestFolderInput != null)
                    svnUI.LoadDestFolderInput.SetTextWithoutNotify(svnManager.WorkingDir ?? string.Empty);

                if (svnUI.LoadPrivateKeyInput != null)
                    svnUI.LoadPrivateKeyInput.SetTextWithoutNotify(svnManager.CurrentKey ?? string.Empty);
            });
        }

        public void ClearSceneReferences()
        {
            _cachedSelectionPanel = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            _cachedSelectionPanel = null;
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _loadCts, null));
            GC.SuppressFinalize(this);
        }

        private static void EnqueueOnMainThread(Action action)
        {
            if (action == null || SVNLogBridge.IsShuttingDown) return;
            try { UnityMainThreadDispatcher.Enqueue(action); }
            catch { }
        }

        private static void ScheduleCancelAndDispose(CancellationTokenSource cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            _ = Task.Delay(1000).ContinueWith(_ =>
            {
                try { cts.Dispose(); } catch { }
            }, TaskScheduler.Default);
        }

        private static void LogLineSafe(string msg, bool append = true)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogLine(msg, append); } catch { }
        }

        private static void LogErrorSafe(string msg)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogError(msg); } catch { }
        }

        private static void LogOutputSafe(string msg)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogToOutput(msg); } catch { }
        }

        private static void LogErrorOutputSafe(string msg)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogErrorToOutput(msg); } catch { }
        }
    }
}
