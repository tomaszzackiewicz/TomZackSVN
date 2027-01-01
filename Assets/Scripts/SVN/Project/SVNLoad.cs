using System;
using System.Diagnostics;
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
        private int _loadGeneration = 0;
        private int _checkoutInProgress = 0;
        private CancellationTokenSource _loadCts;
        private ProjectSelectionPanel _cachedSelectionPanel;

        public SVNLoad(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        public void LoadRepoPathAndRefresh()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            // FIX: blokujemy tylko checkout. Przelaczanie istniejacego WC
            // ma anulowac poprzednie ladowanie, a nie dostawac
            // "Another operation is running" przez kilkanascie sekund.
            if (Volatile.Read(ref _checkoutInProgress) == 1)
            {
                LogLineSafe("<color=#8B0000>>Checkout in progress. Please wait.</color>");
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
                return;
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                LogLineSafe("<color=#FFAA00>Error:</color> Invalid destination path!");
                return;
            }

            // FIX: klucz TEGO projektu przed jakimkolwiek svn, na main thread.
            // Async leci juz przez Task.Run, wiec ustawianie KeyPath w srodku
            // LoadRepoPathAndRefreshAsync byloby z watku tla.
            string previousKeyPath = SvnRunner.KeyPath ?? string.Empty;
            SvnRunner.KeyPath = keyPath ?? string.Empty;

            int generation = Interlocked.Increment(ref _loadGeneration);
            Interlocked.Exchange(ref _isBusy, 1);

            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _loadCts, newCts);
            ScheduleCancelAndDispose(oldCts);

            // FIX: natychmiastowa reakcja na klikniecie. Napis ustawiamy
            // PRZED LoadProject, wiec render statusu go nadpisze.
            if (svnUI?.TreeDisplay != null)
                SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "<i>Loading changes...</i>", "TREE", append: false);
            svnManager?.PanelHandler?.Button_CloseLoad();

            _ = Task.Run(() => LoadRepoPathAndRefreshAsync(path, manualUrl, keyPath, previousKeyPath, generation, newCts.Token))
                .ContinueWith(t =>
                {
                    if (Volatile.Read(ref _loadGeneration) != generation) return;

                    Interlocked.Exchange(ref _isBusy, 0);

                    // FIX: nie dispose'ujemy newCts tutaj, bo DetectUrlInBackgroundAsync
                    // uzywa tokenu z tego zrodla jeszcze po zakonczeniu loadu.
                    // Stary CTS sprzata nastepne ladowanie albo Dispose.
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

        private async Task LoadRepoPathAndRefreshAsync(string path, string manualUrl, string keyPath, string previousKeyPath, int generation, CancellationToken token)
        {
            bool loadedProject = false;

            bool IsCurrent()
            {
                try
                {
                    return generation == Volatile.Read(ref _loadGeneration) &&
                           !token.IsCancellationRequested &&
                           Volatile.Read(ref _disposed) == 0 &&
                           !SVNLogBridge.IsShuttingDown;
                }
                catch { return false; }
            }

            void ShowTreeError(string msg)
            {
                EnqueueOnMainThread(() =>
                {
                    if (!IsCurrent()) return;
                    if (svnUI?.TreeDisplay != null)
                        SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, msg, "TREE", append: false);
                });
            }

            void RestoreKeyIfNotLoaded()
            {
                EnqueueOnMainThread(() =>
                {
                    if (generation != Volatile.Read(ref _loadGeneration)) return;
                    if (!loadedProject)
                        SvnRunner.KeyPath = previousKeyPath ?? string.Empty;
                });
            }

            if (!IsCurrent()) return;

            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                LogLineSafe("<color=#FFAA00>Error:</color> Invalid destination path!");
                ShowTreeError("<color=#FFAA00>Invalid destination path.</color>");
                RestoreKeyIfNotLoaded();
                return;
            }

            if (!string.IsNullOrEmpty(manualUrl) && !IsValidSvnUrl(manualUrl))
            {
                LogLineSafe("<color=#FFAA00>Error:</color> Invalid SVN URL. Expected svn://, svn+ssh://, http:// or https://.");
                ShowTreeError("<color=#FFAA00>Invalid SVN URL.</color>");
                RestoreKeyIfNotLoaded();
                return;
            }

            LogLineSafe($"<b>Processing path:</b> <color=green>{path}</color>", append: false);

            try
            {
                string normalizedPath = path.Replace('\\', '/').TrimEnd('/');

                EnqueueOnMainThread(() =>
                {
                    if (!IsCurrent()) return;
                    if (svnUI?.LoadDestFolderInput != null)
                        svnUI.LoadDestFolderInput.SetTextWithoutNotify(normalizedPath);
                });

                bool hasSvnFolder = Directory.Exists(Path.Combine(normalizedPath, ".svn"));

                if (!hasSvnFolder && string.IsNullOrWhiteSpace(manualUrl))
                {
                    LogLineSafe("<color=#FFAA00>Error:</color> Path is not a repository and no URL provided!");
                    ShowTreeError("<color=#FFAA00>Path is not a repository and no URL provided.</color>");
                    RestoreKeyIfNotLoaded();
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
                    Interlocked.Exchange(ref _checkoutInProgress, 1);
                    try
                    {
                        await SvnRunner.RunAsync($"checkout \"{manualUrl}\" .{forceFlag}", normalizedPath, token: token).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _checkoutInProgress, 0);
                    }
                    LogLineSafe("<color=green>Checkout completed!</color>");
                }
                else if (!string.IsNullOrWhiteSpace(manualUrl))
                {
                    LogLineSafe(
                        $"<color=#88CCFF>[SVNLoad]</color> Using user-provided URL (ignoring working-copy metadata): {manualUrl}");
                }

                // FIX: bez GetRepoUrl tutaj. To svn info --xml przez siec
                // i trzymalo przelaczanie projektu do timeoutu 15 s, mimo ze
                // URL nie jest potrzebny do zaladowania working copy.
                // Wykrywanie URL idzie w tle po LoadProject.
                if (!IsCurrent()) return;

                string urlForProject = manualUrl ?? string.Empty;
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

                // LoadProject w srodku robi InitializeActiveProject, a tam jest
                // juz pelny RefreshStatus. SVNLoad nie doklada zadnego drugiego
                // refreshu: wczesniej RefreshStatusAfterLoadAsync odpalal kolejny
                // pelny status 250 ms po loadzie i to on wygladal jak zawieszenie.
                var loadSw = Stopwatch.StartNew();
                bool loaded = svnManager != null && await svnManager.LoadProject(project).ConfigureAwait(false);
                loadSw.Stop();

                if (!loaded)
                {
                    if (IsCurrent())
                    {
                        LogLineSafe("<color=#FFAA00>Error:</color> Project could not be loaded (working copy invalid).");
                        ShowTreeError("<color=#FFAA00>Project could not be loaded (working copy invalid).</color>");
                    }
                    RestoreKeyIfNotLoaded();
                    return;
                }

                loadedProject = true;

                if (!IsCurrent()) return;

                LogLineSafe($"<color=#88CCFF>[SVNLoad]</color> LoadProject took {loadSw.ElapsedMilliseconds} ms.");

                // FIX: bez fallbacku na svnManager.RepositoryUrl. RefreshRepositoryInfo
                // idzie w tle, wiec RepositoryUrl moze byc jeszcze URL-em starego
                // projektu i zapisalby sie do nowego. Pusty URL nie kasuje
                // zapisanego, a wykryty dochodzi z DetectUrlInBackgroundAsync.
                string urlSnapshot = urlForProject;

                // FIX: rejestracja i RefreshList w osobnych akcjach dispatchera.
                // Panel jest juz zamkniety od klikniecia, nie zamykamy go tu
                // drugi raz, bo uzytkownik mogl go w miedzyczasie otworzyc.
                EnqueueOnMainThread(() =>
                {
                    if (!IsCurrent()) return;

                    RegisterProjectInList(normalizedPath, keySnapshot, urlSnapshot);

                    if (svnUI?.LoadRepoUrlInput != null && !string.IsNullOrWhiteSpace(urlSnapshot))
                        svnUI.LoadRepoUrlInput.SetTextWithoutNotify(urlSnapshot);
                });

                EnqueueOnMainThread(() =>
                {
                    if (!IsCurrent()) return;

                    if (_cachedSelectionPanel == null)
                    {
                        _cachedSelectionPanel = UnityEngine.Object.FindAnyObjectByType<ProjectSelectionPanel>(
                            FindObjectsInactive.Exclude);
                    }

                    _cachedSelectionPanel?.RefreshList();
                });

                LogLineSafe("<color=green>SUCCESS:</color> System synchronized.");

                // Auto-detect dopiero po zamknieciu panelu i w tle, zeby skan
                // katalogow nie blokowal zwolnienia _isBusy ani przelaczania.
                _ = AutoDetectPathsInBackgroundAsync(normalizedPath, generation);

                if (string.IsNullOrWhiteSpace(manualUrl))
                    _ = DetectUrlInBackgroundAsync(normalizedPath, keySnapshot, generation, token);
            }
            catch (OperationCanceledException)
            {
                if (IsCurrent())
                    LogLineSafe("<color=#8B0000>>[SVNLoad] Operation canceled.</color>");
                RestoreKeyIfNotLoaded();
            }
            catch (Exception ex)
            {
                RestoreKeyIfNotLoaded();
                if (!IsCurrent()) return;
                LogOutputSafe($"<color=#FFAA00>Operation Failed:</color> {ex.Message}");
                LogErrorOutputSafe($"[SVN] Load Error: {ex}");
                ShowTreeError("<color=red>Load failed. See output log.</color>");
            }
        }

        private async Task DetectUrlInBackgroundAsync(string normalizedPath, string keySnapshot, int generation, CancellationToken token)
        {
            try
            {
                // Bez timeoutu. Token anuluje sie przy nastepnym
                // przelaczeniu projektu albo zamykaniu aplikacji.
                string detectedUrl = await SvnRunner.GetRepoUrlAsync(normalizedPath, token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(detectedUrl)) return;
                if (generation != Volatile.Read(ref _loadGeneration)) return;

                string currentDir = (svnManager?.WorkingDir ?? string.Empty)
                    .Replace('\\', '/')
                    .TrimEnd('/');
                if (!string.Equals(currentDir, normalizedPath, StringComparison.OrdinalIgnoreCase))
                    return;

                if (svnManager?.CurrentProject != null)
                    svnManager.CurrentProject.repoUrl = detectedUrl;

                EnqueueOnMainThread(() =>
                {
                    if (generation != Volatile.Read(ref _loadGeneration)) return;
                    RegisterProjectInList(normalizedPath, keySnapshot, detectedUrl);
                    if (svnUI?.LoadRepoUrlInput != null)
                        svnUI.LoadRepoUrlInput.SetTextWithoutNotify(detectedUrl);
                });
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    LogLineSafe($"<color=#FFAA00>[SVNLoad]</color> Repository URL detection skipped: {ex.Message}");
            }
        }

        private async Task AutoDetectPathsInBackgroundAsync(string expectedDir, int generation)
        {
            try
            {
                await Task.Yield();

                if (svnManager == null ||
                    generation != Volatile.Read(ref _loadGeneration) ||
                    Volatile.Read(ref _disposed) == 1 ||
                    SVNLogBridge.IsShuttingDown)
                {
                    return;
                }

                string currentDir = (svnManager.WorkingDir ?? string.Empty)
                    .Replace('\\', '/')
                    .TrimEnd('/');

                if (!string.Equals(currentDir, expectedDir, StringComparison.OrdinalIgnoreCase))
                    return;

                var settingsModule = svnManager.GetModule<SVNSettings>();
                if (settingsModule == null)
                    return;

                LogLineSafe("<color=blue>[SVNLoad]</color> Auto-detecting path settings...");
                settingsModule.AutoDetectPathsAfterProjectLoad();
            }
            catch (Exception autoEx)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    LogLineSafe($"<color=#FFAA00>[SVNLoad]</color> Auto-detect skipped: {autoEx.Message}");
            }
        }

        private void RegisterProjectInList(string path, string key, string url)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            ProjectSettings.AddOrUpdateProject(path, (p, created) =>
            {
                if (created || string.IsNullOrWhiteSpace(p.projectName))
                {
                    string auto = SVNProjectNaming.BuildDisplayName(url, path);
                    if (!string.IsNullOrWhiteSpace(auto))
                        p.projectName = auto;
                }

                // FIX: pusty URL nie kasuje zapisanego adresu repozytorium.
                if (!string.IsNullOrWhiteSpace(url))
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

            Interlocked.Increment(ref _loadGeneration);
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