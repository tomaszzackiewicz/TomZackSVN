using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using System.Xml.Linq;

using System.Globalization;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace SVN.Core
{
    public class SVNManager : MonoBehaviour
    {
        public static SVNManager Instance { get; private set; }

        public event Action<SVNProject> OnProjectChanged;
        public event Action<SVNProjectInfoSnapshot> OnSnapshotChanged;
        public event Action OnRepositoryStateChanged;
        public event Action<bool> OnProcessingStateChanged;

        public const string KEY_REPO_URL = "SVN_Persisted_RepositoryURL";
        public const string KEY_WORKING_DIR = "SVN_Persisted_WorkingDir";
        public const string KEY_SSH_PATH = "SVN_Persisted_SSHKeyPath";
        public const string KEY_TEXTEDITOR_TOOL = "SVN_Persisted_MergeTool";
        public const string KEY_RESOLVE_TOOL = "SVN_Persisted_ResolveTool";
        public const string KEY_DIFF_TOOL = "SVN_Persisted_DiffTool";
        public const string KEY_BLAME_TOOL = "SVN_Persisted_BlameTool";
        public const string KEY_SSH_OPTIONS = "SVN_Persisted_SshOptions";

        [Header("UI References")]
        [SerializeField] private SVNUI svnUI = null;
        [SerializeField] private GameObject loadingOverlay = null;
        [SerializeField] private PanelHandler panelHandler = null;
        [SerializeField] private GameObject mainUIPanel;
        [SerializeField] private ProjectSelectionPanel projectSelectionPanel;

        [Header("Project Load Safety")]
        [SerializeField] private bool autoSwitchRootCheckoutToTrunk = false;

        private static readonly AsyncReaderWriterLock _managerLock = new();
        private readonly SemaphoreSlim _projectLoadGate = new SemaphoreSlim(1, 1);

        private bool _ignoreSync;
        private float _lastFocusRefreshTime;
        private string currentUserName = "Unknown";
        private string workingDir = string.Empty;
        private string currentKey = string.Empty;
        private string mergeToolPath = string.Empty;
        private int _focusRefreshRunning;
        public SVNOperationInfo OperationInfo;
        private bool _isApplyingSnapshot;
        private int _locksRefreshRunning = 0;
        public SVNLockCache LockCache = new SVNLockCache();
        private FileSystemWatcher _folderWatcher;
        private FileSystemWatcher _subscribedWatcher;
        private int _isUpdatingSize = 0;
        private int _diskChangesDetectedFlag = 0;
        private int _restartingWatcher = 0;
        private int _isDestroyed = 0;
        private string sshOptions = "-o ServerAliveInterval=15 -o ServerAliveCountMax=10 -o IPQoS=throughput";

        private long _lastDiskEventTimestamp = 0;
        private const int DiskDebounceMs = 1500;

        private SVNPollingService _cachedPoller;

        private CancellationTokenSource _refreshStatusCts;
        private CancellationTokenSource _projectSwitchDebounceCts;
        private CancellationTokenSource _watcherRestartCts;
        private CancellationTokenSource _lifetimeCts;
        private CancellationTokenSource _saveProjectDebounceCts;

        private readonly Dictionary<Type, SVNBase> _modules = new Dictionary<Type, SVNBase>();
        private bool _isProcessing;

        public string SessionToken { get; private set; } = Guid.NewGuid().ToString("N")[..8].ToUpper();
        public SVNProject CurrentProject { get; private set; }
        public bool WasUpdateCanceled { get; set; }
        public SVNProjectInfoSnapshot CurrentSnapshot { get; set; }
        public bool IsUpdateRunning { get; set; }
        public bool LastUpdateSucceeded { get; set; }
        public HashSet<string> ExpandedPaths { get; set; } = new HashSet<string>();
        public Dictionary<string, (string status, string size)> CurrentStatusDict { get; set; } = new Dictionary<string, (string status, string size)>();
        public string RepositoryUrl { get; set; } = string.Empty;
        public PanelHandler PanelHandler => panelHandler;
        public ProjectSelectionPanel ProjectSelectionPanel => projectSelectionPanel;
        public GameObject MainUIPanel => mainUIPanel;
        public string CurrentUserName => currentUserName;
        public bool SvnClientAvailable { get; private set; } = true;
        public string DiffToolPath { get; set; } = string.Empty;
        public string ResolveToolPath { get; set; } = string.Empty;
        public string BlameToolPath { get; set; } = string.Empty;
        public string SshOptions { get => sshOptions; set => sshOptions = value; }
        public string UpdateInterruptedReason { get; private set; }

        private bool IsAliveAndActive =>
            this != null &&
            Volatile.Read(ref _isDestroyed) == 0 &&
            !SVNLogBridge.IsShuttingDown &&
            _lifetimeCts != null &&
            !_lifetimeCts.IsCancellationRequested;

        private static string UpdateInterruptedKey(string workingDir)
        {
            string norm = (workingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            return "SVN_UpdateMarker_" + norm;
        }

        public void MarkUpdateRunning()
        {
            if (string.IsNullOrWhiteSpace(WorkingDir)) return;

            try
            {
                string preRev = CurrentSnapshot?.Revision ?? string.Empty;
                PlayerPrefs.SetString(UpdateInterruptedKey(WorkingDir), "running|" + preRev);
            }
            catch { }
        }

        public void MarkUpdateInterrupted(string reason)
        {
            if (string.IsNullOrWhiteSpace(WorkingDir)) return;

            try
            {
                string preRev = string.Empty;
                string existing = PlayerPrefs.GetString(UpdateInterruptedKey(WorkingDir), string.Empty);

                if (existing.StartsWith("running|", StringComparison.Ordinal))
                    preRev = existing.Substring("running|".Length);

                if (string.IsNullOrEmpty(preRev))
                    preRev = CurrentSnapshot?.Revision ?? string.Empty;

                string payload = "interrupted|" + DateTime.UtcNow.ToString("o") + "|" +
                                 (reason ?? string.Empty) + "|" + preRev;

                PlayerPrefs.SetString(UpdateInterruptedKey(WorkingDir), payload);
                PlayerPrefs.Save();
            }
            catch { }
        }

        public void ClearUpdateInterrupted()
        {
            if (string.IsNullOrWhiteSpace(WorkingDir)) return;

            try
            {
                PlayerPrefs.DeleteKey(UpdateInterruptedKey(WorkingDir));
                PlayerPrefs.Save();
            }
            catch { }

            UpdateInterruptedReason = null;
        }

        public string GetUpdateInterruptedReason(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return null;

            try
            {
                string raw = PlayerPrefs.GetString(UpdateInterruptedKey(workingDir), string.Empty);
                if (string.IsNullOrEmpty(raw)) return null;

                if (raw.StartsWith("running|", StringComparison.Ordinal))
                    return "Previous session was interrupted during update.";

                if (raw.StartsWith("interrupted|", StringComparison.Ordinal))
                {
                    string[] parts = raw.Split(new[] { '|' }, 4);
                    string reason = parts.Length >= 3 ? parts[2] : string.Empty;
                    return string.IsNullOrWhiteSpace(reason)
                        ? "Previous update was interrupted."
                        : reason;
                }
            }
            catch { }

            return null;
        }

        public string GetUpdateInterruptedPreRev(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return null;

            try
            {
                string raw = PlayerPrefs.GetString(UpdateInterruptedKey(workingDir), string.Empty);
                if (string.IsNullOrEmpty(raw)) return null;

                if (raw.StartsWith("running|", StringComparison.Ordinal))
                    return raw.Substring("running|".Length);

                if (raw.StartsWith("interrupted|", StringComparison.Ordinal))
                {
                    string[] parts = raw.Split(new[] { '|' }, 4);
                    return parts.Length >= 4 ? parts[3] : null;
                }
            }
            catch { }

            return null;
        }

        public bool ApplyInterruptedRevisionCorrection()
        {
            if (string.IsNullOrEmpty(UpdateInterruptedReason)) return false;

            string preRev = GetUpdateInterruptedPreRev(WorkingDir);
            if (string.IsNullOrEmpty(preRev) || preRev == "Unknown") return false;

            var snap = CurrentSnapshot;
            if (snap == null) return false;

            bool changed = !string.Equals(snap.Revision, preRev, StringComparison.Ordinal);
            snap.Revision = preRev;
            snap.UpdateInterrupted = true;
            snap.UpdateInterruptedReason = UpdateInterruptedReason;

            if (changed && !SVNLogBridge.IsShuttingDown)
            {
                SVNLogBridge.LogToOutput(
                    $"<color=yellow>[SVN] Interrupted marker: forcing displayed revision to " +
                    $"r{preRev} (svn info may report a bumped value).</color>");
            }

            return changed;
        }

        public void SetCurrentStatus(Dictionary<string, (string status, string size)> data)
        {
            CurrentStatusDict = data ?? new Dictionary<string, (string status, string size)>();
        }

        public void RaiseRepositoryStateChanged()
        {
            if (!IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(InvokeRepositoryStateChangedSubscribers);
        }

        private void InvokeRepositoryStateChangedSubscribers()
        {
            if (!IsAliveAndActive) return;

            var handlers = OnRepositoryStateChanged?.GetInvocationList();
            if (handlers == null) return;

            // FIX: kazdy subskrybent w osobnej akcji dispatchera.
            // Suma handlerow w jednej akcji kosztowala okolo 17 ms.
            foreach (var handler in handlers)
            {
                var captured = (Action)handler;
                UnityMainThreadDispatcher.Enqueue(() =>
                    InvokeRepositoryStateChangedHandler(captured));
            }
        }

        private void InvokeRepositoryStateChangedHandler(Action handler)
        {
            if (!IsAliveAndActive) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                handler.Invoke();
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVNManager] OnRepositoryStateChanged handler: {ex.Message}");
            }
            watch.Stop();

            if (watch.ElapsedMilliseconds > 4)
            {
                string name = (handler.Method.DeclaringType?.Name + "." + handler.Method.Name)
                    .Replace('<', '[').Replace('>', ']');
                LogLineSafe(
                    $"<color=#FFAA00>[SVNManager]</color> OnRepositoryStateChanged " +
                    $"{name} {watch.ElapsedMilliseconds} ms");
            }
        }

        public string WorkingDir
        {
            get => workingDir;
            set
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    workingDir = value;
                    return;
                }

                var sb = new StringBuilder(value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    if (!char.IsControl(c) && c != '\u00A0' && c != '\u200B')
                        sb.Append(c);
                }
                workingDir = sb.ToString().Trim();
            }
        }

        public bool DiskChangesDetected
        {
            get => Interlocked.CompareExchange(ref _diskChangesDetectedFlag, 0, 0) == 1;
            set => Interlocked.Exchange(ref _diskChangesDetectedFlag, value ? 1 : 0);
        }

        public string CurrentKey { get => currentKey; set => currentKey = value; }
        public string MergeToolPath { get => mergeToolPath; set => mergeToolPath = value; }

        public bool IsProcessing
        {
            get => _isProcessing;
            set
            {
                if (_isProcessing == value) return;
                _isProcessing = value;

                if (Volatile.Read(ref _isDestroyed) == 1) return;

                bool processingSnapshot = value;
                UnityMainThreadDispatcher.Enqueue(() =>
                    InvokeProcessingStateChangedSubscribers(processingSnapshot));
            }
        }

        private void InvokeProcessingStateChangedSubscribers(bool isProcessing)
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || this == null) return;

            var handlers = OnProcessingStateChanged?.GetInvocationList();
            if (handlers == null) return;

            foreach (var handler in handlers)
            {
                var captured = (Action<bool>)handler;
                UnityMainThreadDispatcher.Enqueue(() =>
                    InvokeProcessingStateChangedHandler(captured, isProcessing));
            }
        }

        private void InvokeProcessingStateChangedHandler(Action<bool> handler, bool isProcessing)
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || this == null) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                handler.Invoke(isProcessing);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVNManager] OnProcessingStateChanged handler: {ex.Message}");
            }
            watch.Stop();

            if (watch.ElapsedMilliseconds > 4)
            {
                string name = (handler.Method.DeclaringType?.Name + "." + handler.Method.Name)
                    .Replace('<', '[').Replace('>', ']');
                LogLineSafe(
                    $"<color=#FFAA00>[SVNManager]</color> OnProcessingStateChanged " +
                    $"{name} {watch.ElapsedMilliseconds} ms");
            }
        }

        private void Awake()
        {
            var totalWatch = System.Diagnostics.Stopwatch.StartNew();

            Application.runInBackground = true;

            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            Volatile.Write(ref _isDestroyed, 0);

            _lifetimeCts = new CancellationTokenSource();

            var loggerWatch = System.Diagnostics.Stopwatch.StartNew();
            SVNLogger.Initialize();
            loggerWatch.Stop();

            if (svnUI == null)
            {
                LogErrorOutputSafe("[SVN] CRITICAL: svnUI reference is not assigned in SVNManager Inspector!");
                LogPerfSafe($"[STARTUP] SVNManager.Awake total={totalWatch.ElapsedMilliseconds} ms, " +
                            $"logger={loggerWatch.ElapsedMilliseconds} ms, modules=skipped (svnUI null)");
                return;
            }

            svnUI.SvnManager = this;

            var modulesWatch = System.Diagnostics.Stopwatch.StartNew();
            InitializeAllModules();
            modulesWatch.Stop();

            SvnRunner.OnProcessingStateChanged -= OnSvnProcessingChanged;
            SvnRunner.OnProcessingStateChanged += OnSvnProcessingChanged;

            _cachedPoller = GetComponent<SVNPollingService>();

            totalWatch.Stop();
            LogPerfSafe($"[STARTUP] SVNManager.Awake total={totalWatch.ElapsedMilliseconds} ms, " +
                        $"logger={loggerWatch.ElapsedMilliseconds} ms, " +
                        $"modules={modulesWatch.ElapsedMilliseconds} ms");
        }

        private void Update()
        {
            if (Volatile.Read(ref _isDestroyed) == 1) return;

            var bar = GetModule<SVNBar>();
            bar?.Tick();

            if (DiskChangesDetected)
            {
                long currentTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                long elapsedTicks = currentTimestamp - Interlocked.Read(ref _lastDiskEventTimestamp);
                double elapsedMs = (double)elapsedTicks / System.Diagnostics.Stopwatch.Frequency * 1000.0;

                if (elapsedMs >= DiskDebounceMs)
                {
                    DiskChangesDetected = false;
                    if (!IsUpdateRunning && !IsProcessing && !string.IsNullOrEmpty(WorkingDir) && gameObject.activeInHierarchy)
                    {
                        _ = RefreshStatus(force: false);
                    }
                }
            }
        }

        private void InitializeAllModules()
        {
            var initWatch = System.Diagnostics.Stopwatch.StartNew();

            _modules.Clear();

            try
            {
                RegisterModuleTimed("SVNAdd", () => new SVNAdd(svnUI, this));
                RegisterModuleTimed("SVNBranchTag", () => new SVNBranchTag(svnUI, this));
                RegisterModuleTimed("SVNCheckout", () => new SVNCheckout(svnUI, this));
                RegisterModuleTimed("SVNClean", () => new SVNClean(svnUI, this));
                RegisterModuleTimed("SVNCommit", () => new SVNCommit(svnUI, this));
                RegisterModuleTimed("SVNExternal", () => new SVNExternal(svnUI, this));
                RegisterModuleTimed("SVNLoad", () => new SVNLoad(svnUI, this));
                RegisterModuleTimed("SVNLock", () => new SVNLock(svnUI, this));
                RegisterModuleTimed("SVNLog", () => new SVNLog(svnUI, this));
                RegisterModuleTimed("SVNMerge", () => new SVNMerge(svnUI, this));
                RegisterModuleTimed("SVNMissing", () => new SVNMissing(svnUI, this));
                RegisterModuleTimed("SVNResolve", () => new SVNResolve(svnUI, this));
                RegisterModuleTimed("SVNRevert", () => new SVNRevert(svnUI, this));
                RegisterModuleTimed("SVNSettings", () => new SVNSettings(svnUI, this));
                RegisterModuleTimed("SVNShelve", () => new SVNShelve(svnUI, this));
                RegisterModuleTimed("SVNStatus", () => new SVNStatus(svnUI, this));
                RegisterModuleTimed("SVNTerminal", () => new SVNTerminal(svnUI, this));
                RegisterModuleTimed("SVNUpdate", () => new SVNUpdate(svnUI, this));
                RegisterModuleTimed("SVNDiff", () => new SVNDiff(svnUI, this));
                RegisterModuleTimed("SVNBlame", () => new SVNBlame(svnUI, this));
                RegisterModuleTimed("SVNRevGraph", () => new SVNRevGraph(svnUI, this));
                RegisterModuleTimed("SVNBar", () => new SVNBar(svnUI, this));
                RegisterModuleTimed("SVNIgnore", () => new SVNIgnore(svnUI, this));
                RegisterModuleTimed("SVNRepoBrowser", () => new SVNRepoBrowser(svnUI, this));
                RegisterModuleTimed("SVNRevision", () => new SVNRevision(svnUI, this));
                RegisterModuleTimed("SVNRepoRepair", () => new SVNRepoRepair(svnUI, this));
                RegisterModuleTimed("SVNSnapshot", () => new SVNSnapshot(svnUI, this));
                RegisterModuleTimed("SVNFileProtection", () => new SVNFileProtection(svnUI, this));
                RegisterModuleTimed("SVNAutoLock", () => new SVNAutoLock(svnUI, this));
                RegisterModuleTimed("SVNProperties", () => new SVNProperties(svnUI, this));
                RegisterModuleTimed("SVNInfo", () => new SVNInfo(svnUI, this));

                initWatch.Stop();
                LogPerfSafe($"[STARTUP] InitializeAllModules {_modules.Count} modules " +
                            $"in {initWatch.ElapsedMilliseconds} ms");
                LogOutputSafe($"<color=green>[SVN] Successfully initialized {_modules.Count} modules manually in {initWatch.ElapsedMilliseconds} ms.</color>");
            }
            catch (Exception e)
            {
                initWatch.Stop();
                LogPerfSafe($"[STARTUP] InitializeAllModules FAILED after {initWatch.ElapsedMilliseconds} ms, " +
                            $"registered={_modules.Count}, error={e.Message}");
                LogErrorOutputSafe($"[SVN] Manual initialization failed: {e.Message}");
            }
        }

        private void RegisterModuleTimed<T>(string name, Func<T> factory) where T : SVNBase
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            T module = factory();
            RegisterModule(module);
            watch.Stop();

            if (watch.ElapsedMilliseconds >= 2)
                LogPerfSafe($"[STARTUP] Module {name} ctor {watch.ElapsedMilliseconds} ms");
        }

        private static void LogPerfSafe(string msg)
        {
            try { SVNLogBridge.LogToFile(msg, "PERF"); } catch { }
        }

        private void RegisterModule<T>(T module) where T : SVNBase
        {
            _modules[typeof(T)] = module;
        }

        public T GetModule<T>() where T : SVNBase
        {
            if (_modules.TryGetValue(typeof(T), out var module))
                return (T)module;
            return null;
        }

        public string GetRepoRoot() => SVNAssetLocator.GetRepoRoot(RepositoryUrl);
        public string ParseRevision(string input) => SVNAssetLocator.ParseRevision(input);

        public async Task SetWorkingDirectory(string path)
        {
            if (!IsAliveAndActive) return;

            await _managerLock.EnterWriteAsync(_lifetimeCts.Token).ConfigureAwait(false);
            try
            {
                if (string.IsNullOrEmpty(path))
                {
                    CurrentProject = null;
                    return;
                }
                WorkingDir = SVNAssetLocator.NormalizePath(path);
                LogOutputSafe($"[SVN] Working Directory set to: {WorkingDir}");
                await RefreshRepositoryInfo().ConfigureAwait(false);
            }
            finally
            {
                _managerLock.ExitWrite();
            }
        }

        private void Start()
        {
            if (!IsAliveAndActive) return;

            // FIX: bylo StartDeferred z dwoma yield return null, wiec
            // StartAsync ruszal dopiero w klatce 3, a Initialize po
            // klatce 4. Pierwszy render mijal bezczynnie. Teraz praca
            // w tle startuje w klatce 1, a UI i tak idzie przez
            // dispatcher, ktory wykonuje akcje po Startach.
            _ = StartAsync().ContinueWith(t =>
            {
                if (t.IsFaulted && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogException(t.Exception);
            }, TaskScheduler.Default);
        }

        private async Task StartAsync()
        {
            if (!IsAliveAndActive || svnUI == null) return;

            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            long warmupMs = 0, projectsMs = 0, verifyWaitMs = 0;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                SetupInputListeners();
            });

            string lastPath = PlayerPrefs.GetString("SVN_LastOpenedProjectPath", string.Empty);
            string pausedCheckoutPath = PlayerPrefs.GetString("SVN_CheckoutPaused_Path", string.Empty);

            var warmupWatch = System.Diagnostics.Stopwatch.StartNew();

            // FIX: odczyt SVNPrefs z puli czeka na klatke dispatchera,
            // dwa sekwencyjne odczyty w InitializeActiveProject kosztowaly
            // cache=31 ms. Tu jestesmy jeszcze na glownym watku, wiec
            // warmup znanych kluczy kosztuje praktycznie zero, a pozniejsze
            // odczyty z puli trafiaja w cache w pamieci.
            var warmUpKeys = new List<string>
    {
        KEY_REPO_URL,
        KEY_WORKING_DIR,
        KEY_SSH_PATH,
        KEY_TEXTEDITOR_TOOL,
        KEY_RESOLVE_TOOL,
        KEY_DIFF_TOOL,
        KEY_BLAME_TOOL,
        KEY_SSH_OPTIONS,
        "SVN_CachedClientVersion",
        "SVN_LastOpenedProjectPath",
        "SVN_LastOpenedProjectId",
        "SVN_CheckoutPaused_Path"
    };

            if (!string.IsNullOrEmpty(lastPath))
            {
                // Klucze dynamiczne cache repo i usera dla ostatniego
                // projektu. Jesli format sciezki rozjedzie sie z WorkingDir,
                // bedzie zwykly miss i odczyt przez dispatcher, bez bledu.
                warmUpKeys.Add(CachedRepoUrlKey(lastPath.TrimEnd('/', '\\')));
                warmUpKeys.Add(CachedUserNameKey(lastPath));
            }

            SVNPrefs.WarmUpStrings(warmUpKeys.ToArray());
            warmupWatch.Stop();
            warmupMs = warmupWatch.ElapsedMilliseconds;

            // FIX: Verify z cache albo spawn --version nie musi czekac
            // na LoadProjects, oba ida rownolegle na threadpoolu.
            var projectsWatch = System.Diagnostics.Stopwatch.StartNew();
            var projectsTask = Task.Run(() => ProjectSettings.LoadProjects());
            var verifyTask = Task.Run(() => VerifySvnClientInstalledAsync());

            var projects = await projectsTask.ConfigureAwait(false);
            projectsWatch.Stop();
            projectsMs = projectsWatch.ElapsedMilliseconds;
            if (!IsAliveAndActive) return;

            var lastProject = projects.Find(p =>
                !string.IsNullOrEmpty(p.workingDir) &&
                string.Equals(
                    p.workingDir.Replace("\\", "/").TrimEnd('/'),
                    lastPath.Replace("\\", "/").TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase));

            if (!string.IsNullOrEmpty(pausedCheckoutPath) &&
                Directory.Exists(Path.Combine(pausedCheckoutPath, ".svn")))
            {
                LogOutputSafe(
                    $"<color=yellow>[SVN] Detected paused checkout: {pausedCheckoutPath}. " +
                    "Complete it in the Checkout → Resume panel.</color>");
            }

            var verifyWaitWatch = System.Diagnostics.Stopwatch.StartNew();
            bool svnOk = await verifyTask.ConfigureAwait(false);
            verifyWaitWatch.Stop();
            verifyWaitMs = verifyWaitWatch.ElapsedMilliseconds;
            if (!IsAliveAndActive) return;

            LogPerfSafe($"[PERF] StartAsync preLoad total={totalWatch.ElapsedMilliseconds} ms, " +
                        $"warmup={warmupMs} ms, projects={projectsMs} ms, verifyWait={verifyWaitMs} ms");

            if (svnOk && !string.IsNullOrEmpty(lastPath))
            {
                var validateWatch = System.Diagnostics.Stopwatch.StartNew();
                bool workingCopyAlive =
                    lastProject != null &&
                    !string.IsNullOrWhiteSpace(lastProject.workingDir) &&
                    Directory.Exists(lastProject.workingDir) &&
                    SVNAssetLocator.IsWorkingCopy(lastProject.workingDir);
                validateWatch.Stop();
                LogPerfSafe($"[PERF] StartAsync validate={validateWatch.ElapsedMilliseconds} ms, alive={workingCopyAlive}");

                if (workingCopyAlive && await LoadProject(lastProject).ConfigureAwait(false))
                {
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsAliveAndActive) return;
                        InvokeProjectChangedSubscribers(lastProject);
                        if (projectSelectionPanel != null)
                            projectSelectionPanel.gameObject.SetActive(false);
                    });
                }
                else
                {
                    string missingName = lastProject?.projectName;
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsAliveAndActive) return;
                        GetModule<SVNBar>()?.ShowNoWorkingCopy(missingName);
                    });
                    LogOutputSafe(
                        $"<color=#8B0000>>[SVN] Working copy '{lastProject?.projectName ?? lastPath}' is missing on disk. Showing project selection.</color>");

                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsAliveAndActive) return;
                        if (projectSelectionPanel != null)
                        {
                            projectSelectionPanel.gameObject.SetActive(true);
                            projectSelectionPanel.RefreshList();
                        }
                    });
                }
            }
            else
            {
                CurrentProject = null;
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    projectSelectionPanel?.gameObject.SetActive(true);
                    projectSelectionPanel?.RefreshList();
                });
            }
        }

        public enum SettingsSource { None, Settings, Checkout, Load }

        public void SynchronizeConnectionSettings(
    SettingsSource source,
    string url = null,
    string workingDirValue = null,
    string key = null)
        {
            if (svnUI == null || Volatile.Read(ref _isDestroyed) == 1) return;

            bool changed = false;

            if (url != null && RepositoryUrl != url.Trim())
            {
                RepositoryUrl = url.Trim();
                changed = true;
                GetModule<SVNRepoBrowser>()?.InvalidatePathCache();
            }

            if (workingDirValue != null && workingDirValue != WorkingDir)
            {
                WorkingDir = workingDirValue;
                changed = true;
            }

            if (key != null && key.Trim() != CurrentKey)
            {
                CurrentKey = key.Trim();
                SvnRunner.KeyPath = CurrentKey;
                changed = true;
            }

            if (source != SettingsSource.Settings)
            {
                SyncInputField(svnUI.SettingsRepoUrlInput, RepositoryUrl);
                SyncInputField(svnUI.SettingsWorkingDirInput, WorkingDir);
                SyncInputField(svnUI.SettingsSshKeyPathInput, CurrentKey);
            }

            if (source != SettingsSource.Checkout)
            {
                SyncInputField(svnUI.CheckoutRepoUrlInput, RepositoryUrl);
                SyncInputField(svnUI.CheckoutDestFolderInput, WorkingDir);
                SyncInputField(svnUI.CheckoutPrivateKeyInput, CurrentKey);
            }

            if (source != SettingsSource.Load)
            {
                SyncInputField(svnUI.LoadRepoUrlInput, RepositoryUrl);
                SyncInputField(svnUI.LoadDestFolderInput, WorkingDir);
                SyncInputField(svnUI.LoadPrivateKeyInput, CurrentKey);
            }

            if (changed)
                DebounceSaveProject();
        }

        public void SyncFromCheckoutUI()
        {
            SynchronizeConnectionSettings(
                SettingsSource.Checkout,
                url: svnUI.CheckoutRepoUrlInput.text,
                workingDirValue: svnUI.CheckoutDestFolderInput.text,
                key: svnUI.CheckoutPrivateKeyInput.text);
        }

        public async Task<string> AutoDetectSvnUser()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();

            if (string.IsNullOrEmpty(WorkingDir))
                return currentUserName = "Unknown";

            try
            {
                string fromUrl = SVNAssetLocator.ExtractUserFromUrl(RepositoryUrl ?? string.Empty);
                if (!string.IsNullOrEmpty(fromUrl))
                {
                    currentUserName = fromUrl;
                    watch.Stop();
                    LogPerfSafe($"[PERF] AutoDetectSvnUser source=url {watch.ElapsedMilliseconds} ms");
                    return currentUserName;
                }
            }
            catch { }

            currentUserName = "Detecting...";

            if (!SVNAssetLocator.IsWorkingCopy(WorkingDir))
            {
                currentUserName = Environment.UserName.ToLowerInvariant();
                watch.Stop();
                LogPerfSafe($"[PERF] AutoDetectSvnUser source=env {watch.ElapsedMilliseconds} ms");
                return currentUserName;
            }

            try
            {
                CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
                string xmlOutput = await SvnRunner.RunAsync("info --xml", WorkingDir, false, token).ConfigureAwait(false);
                string detected = SVNAssetLocator.ExtractUserFromUrl(xmlOutput);
                if (!string.IsNullOrEmpty(detected))
                {
                    currentUserName = detected;
                    watch.Stop();
                    LogPerfSafe($"[PERF] AutoDetectSvnUser source=info {watch.ElapsedMilliseconds} ms");
                    return currentUserName;
                }

                string authOutput = await SvnRunner.RunAsync("auth", WorkingDir, false, token).ConfigureAwait(false);
                using var reader = new StringReader(authOutput ?? string.Empty);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("Username:", StringComparison.Ordinal))
                    {
                        currentUserName = trimmed.Substring("Username:".Length).Trim();
                        watch.Stop();
                        LogPerfSafe($"[PERF] AutoDetectSvnUser source=auth {watch.ElapsedMilliseconds} ms");
                        return currentUserName;
                    }
                }
            }
            catch { }

            currentUserName = Environment.UserName.ToLowerInvariant();
            watch.Stop();
            LogPerfSafe($"[PERF] AutoDetectSvnUser source=env-fallback {watch.ElapsedMilliseconds} ms");
            return currentUserName;
        }

        public Task<bool> LoadProject(SVNProject project)
        {
            if (project == null || !IsAliveAndActive) return Task.FromResult(false);

            return Task.Run(() => LoadProjectCore(project));
        }

        public async Task<bool> LoadProjectCore(SVNProject project)
        {
            if (project == null || !IsAliveAndActive) return false;

            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            long gateMs = 0, validateMs = 0, lockSettingsMs = 0, updateProjectMs = 0;
            long postLockMs = 0, initializeMs = 0;
            long enterWriteMs = 0, coreSettingsMs = 0, mergeMs = 0, diffMs = 0;
            long resolveMs = 0, blameMs = 0, sshMs = 0, settersMs = 0;
            long currentProjectMs = 0, normalizeWorkingDirMs = 0, workingDirSetterMs = 0;
            long repoCompareMs = 0, repoSetterMs = 0, invalidateMs = 0;
            long normalizeKeyMs = 0, currentKeySetterMs = 0, keyPathGetterMs = 0;

            CancellationToken lifetimeToken;
            try
            {
                var cts = _lifetimeCts;
                if (cts == null || cts.IsCancellationRequested) return false;
                lifetimeToken = cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            bool gateEntered = false;
            try
            {
                var gateWatch = System.Diagnostics.Stopwatch.StartNew();
                await _projectLoadGate.WaitAsync(lifetimeToken).ConfigureAwait(false);
                gateWatch.Stop();
                gateMs = gateWatch.ElapsedMilliseconds;
                gateEntered = true;

                if (!IsAliveAndActive || IsUpdateRunning) return false;

                var validateWatch = System.Diagnostics.Stopwatch.StartNew();
                bool workingCopyMissing =
                    string.IsNullOrWhiteSpace(project.workingDir) ||
                    !Directory.Exists(project.workingDir) ||
                    !SVNAssetLocator.IsWorkingCopy(project.workingDir);
                validateWatch.Stop();
                validateMs = validateWatch.ElapsedMilliseconds;

                if (workingCopyMissing)
                {
                    LogErrorOutputSafe(
                        $"[SVN] Cannot load project '{project.projectName ?? "?"}': working copy missing at '{project.workingDir}'. Restore it with Checkout.");

                    string missingName = project.projectName;
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsAliveAndActive) return;
                        GetModule<SVNBar>()?.ShowNoWorkingCopy(missingName);
                    });

                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsAliveAndActive) return;
                        if (projectSelectionPanel != null)
                        {
                            projectSelectionPanel.gameObject.SetActive(true);
                            projectSelectionPanel.RefreshList();
                        }
                    });

                    if (!string.IsNullOrWhiteSpace(project.workingDir))
                    {
                        try
                        {
                            await SvnPathSettings.LoadForAsync(project.workingDir).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            LogLineSafe($"<color=#FFAA00>[SVNManager]</color> Auto-detect paths failed: {ex.Message}");
                        }
                    }

                    return false;
                }

                var lockWatch = System.Diagnostics.Stopwatch.StartNew();
                var segWatch = System.Diagnostics.Stopwatch.StartNew();
                await _managerLock.EnterWriteAsync(lifetimeToken).ConfigureAwait(false);
                enterWriteMs = segWatch.ElapsedMilliseconds;
                try
                {
                    segWatch.Restart();
                    CurrentProject = project;
                    currentProjectMs = segWatch.ElapsedMilliseconds;

                    segWatch.Restart();
                    string normalizedWorkingDir = SVNAssetLocator.NormalizePath(project.workingDir);
                    string cleanedWorkingDir = CleanPath(normalizedWorkingDir);
                    normalizeWorkingDirMs = segWatch.ElapsedMilliseconds;

                    segWatch.Restart();
                    WorkingDir = cleanedWorkingDir;
                    workingDirSetterMs = segWatch.ElapsedMilliseconds;

                    segWatch.Restart();
                    string newRepoUrl = project.repoUrl ?? string.Empty;
                    bool repoUrlChanged = !string.Equals(
                        (RepositoryUrl ?? string.Empty).TrimEnd('/'),
                        newRepoUrl.TrimEnd('/'),
                        StringComparison.OrdinalIgnoreCase);
                    repoCompareMs = segWatch.ElapsedMilliseconds;

                    segWatch.Restart();
                    RepositoryUrl = newRepoUrl;
                    repoSetterMs = segWatch.ElapsedMilliseconds;

                    if (repoUrlChanged)
                    {
                        segWatch.Restart();
                        GetModule<SVNRepoBrowser>()?.InvalidatePathCache();
                        invalidateMs = segWatch.ElapsedMilliseconds;
                    }

                    // FIX: bylo NormalizePath(project.privateKeyPath), a przy
                    // pustym kluczu projektu getter SvnRunner.KeyPath, ktory
                    // przy pierwszym odczycie kosztuje 100 ms. KEY_SSH_PATH
                    // jest w warmupie StartAsync, wiec fallback przez prefsy
                    // jest darmowy, tak jak fallbacki narzedzi ponizej.
                    // Getter zostaje tylko, gdy prefsy tez sa puste.
                    segWatch.Restart();
                    string keyCandidate = GetSettingWithFallback(project.privateKeyPath, KEY_SSH_PATH);
                    string normalizedKey = SVNAssetLocator.NormalizePath(keyCandidate);
                    normalizeKeyMs = segWatch.ElapsedMilliseconds;

                    segWatch.Restart();
                    CurrentKey = normalizedKey;
                    currentKeySetterMs = segWatch.ElapsedMilliseconds;

                    if (string.IsNullOrWhiteSpace(CurrentKey))
                    {
                        segWatch.Restart();
                        string runnerKeyPath = SvnRunner.KeyPath;
                        keyPathGetterMs = segWatch.ElapsedMilliseconds;

                        segWatch.Restart();
                        CurrentKey = runnerKeyPath;
                        currentKeySetterMs += segWatch.ElapsedMilliseconds;
                    }

                    coreSettingsMs = currentProjectMs + normalizeWorkingDirMs + workingDirSetterMs
                                     + repoCompareMs + repoSetterMs + invalidateMs
                                     + normalizeKeyMs + currentKeySetterMs + keyPathGetterMs;

                    segWatch.Restart();
                    MergeToolPath = GetSettingWithFallback(project.mergeToolPath, KEY_TEXTEDITOR_TOOL);
                    mergeMs = segWatch.ElapsedMilliseconds;
                    segWatch.Restart();

                    DiffToolPath = GetSettingWithFallback(project.diffToolPath, KEY_DIFF_TOOL);
                    diffMs = segWatch.ElapsedMilliseconds;
                    segWatch.Restart();

                    ResolveToolPath = GetSettingWithFallback(project.resolveToolPath, KEY_RESOLVE_TOOL);
                    resolveMs = segWatch.ElapsedMilliseconds;
                    segWatch.Restart();

                    BlameToolPath = GetSettingWithFallback(project.blameToolPath, KEY_BLAME_TOOL);
                    blameMs = segWatch.ElapsedMilliseconds;
                    segWatch.Restart();

                    SvnRunner.KeyPath = CurrentKey;
                    settersMs = segWatch.ElapsedMilliseconds;
                    segWatch.Restart();

                    SshOptions = GetSettingWithFallback(project.sshOptions, KEY_SSH_OPTIONS)
                                 ?? "-o ServerAliveInterval=15 -o ServerAliveCountMax=10 -o IPQoS=throughput";
                    sshMs = segWatch.ElapsedMilliseconds;
                    segWatch.Restart();

                    SvnRunner.SshOptions = SshOptions;
                    settersMs += segWatch.ElapsedMilliseconds;

                    var updateProjectWatch = System.Diagnostics.Stopwatch.StartNew();
                    ProjectSettings.UpdateProject(project.workingDir, p => p.lastOpened = DateTime.UtcNow);
                    updateProjectWatch.Stop();
                    updateProjectMs = updateProjectWatch.ElapsedMilliseconds;
                }
                finally
                {
                    _managerLock.ExitWrite();
                }
                lockWatch.Stop();
                lockSettingsMs = lockWatch.ElapsedMilliseconds;

                var postLockWatch = System.Diagnostics.Stopwatch.StartNew();

                string interruptedReason = GetUpdateInterruptedReason(WorkingDir);
                UpdateInterruptedReason = interruptedReason;

                if (!string.IsNullOrEmpty(interruptedReason))
                {
                    LogOutputSafe(
                        "<color=#FFAA00><b>[SVN]</b></color> The last update for this project was interrupted:\n" +
                        $"  <color=#FFAA00>{interruptedReason}</color>\n" +
                        "  → Run <b>Update</b> again to complete it (svn will finish missing files automatically).");

                    ApplyInterruptedRevisionCorrection();
                }

                string loadingName = project.projectName ?? "Project";
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    GetModule<SVNBar>()?.SetLoadingContent(loadingName);
                });

                string keySnapshot = CurrentKey;
                string workingDirSnapshot = WorkingDir;
                string repoUrlSnapshot = RepositoryUrl;
                bool snapshotApplying = _isApplyingSnapshot;
                string projectIdSnapshot = project.projectId;

                UnityMainThreadDispatcher.Enqueue(() =>
                    ApplyLoadedProjectSettingsToUI(
                        keySnapshot,
                        workingDirSnapshot,
                        repoUrlSnapshot,
                        projectIdSnapshot,
                        snapshotApplying));

                bool workingDirExists = Directory.Exists(WorkingDir);
                postLockWatch.Stop();
                postLockMs = postLockWatch.ElapsedMilliseconds;

                if (workingDirExists)
                {
                    var initializeWatch = System.Diagnostics.Stopwatch.StartNew();
                    await InitializeActiveProject(project).ConfigureAwait(false);
                    initializeWatch.Stop();
                    initializeMs = initializeWatch.ElapsedMilliseconds;
                }

                LogPerfSafe($"[PERF] LoadProjectCore total={totalWatch.ElapsedMilliseconds} ms, " +
                            $"gate={gateMs} ms, validate={validateMs} ms, lockSettings={lockSettingsMs} ms, " +
                            $"enterWrite={enterWriteMs} ms, core={coreSettingsMs} ms, " +
                            $"currentProject={currentProjectMs} ms, normalizeWorkingDir={normalizeWorkingDirMs} ms, " +
                            $"workingDirSetter={workingDirSetterMs} ms, repoCompare={repoCompareMs} ms, " +
                            $"repoSetter={repoSetterMs} ms, invalidate={invalidateMs} ms, " +
                            $"normalizeKey={normalizeKeyMs} ms, currentKeySetter={currentKeySetterMs} ms, " +
                            $"keyPathGetter={keyPathGetterMs} ms, " +
                            $"merge={mergeMs} ms, diff={diffMs} ms, resolve={resolveMs} ms, " +
                            $"blame={blameMs} ms, ssh={sshMs} ms, setters={settersMs} ms, " +
                            $"updateProject={updateProjectMs} ms, postLock={postLockMs} ms, initialize={initializeMs} ms");

                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (gateEntered)
                {
                    try { _projectLoadGate.Release(); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        private void ApplyLoadedProjectSettingsToUI(
    string keySnapshot,
    string workingDirSnapshot,
    string repoUrlSnapshot,
    string projectIdSnapshot,
    bool snapshotApplying)
        {
            if (!IsAliveAndActive) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();

            SVNPrefs.SetString("SVN_LastOpenedProjectPath", workingDirSnapshot);
            SVNPrefs.SetString("SVN_LastOpenedProjectId", projectIdSnapshot);

            // FIX: bylo ClearCurrentData(), ktore kolejkowalo sie drugi raz.
            // Ta akcja stoi w kolejce dispatchera przed renderem statusu,
            // ale zagniezdzony clear ladowal juz za nim: zmiany sie
            // pokazywaly, clear kasowal dane, a safety-net po 2,5 s
            // robil ClearView i ponowny refresh. Stad migotanie na starcie.
            // Tu jestesmy na glownym watku, wiec clear idzie synchronicznie.
            GetModule<SVNStatus>()?.ClearCurrentDataNow();

            watch.Stop();
            if (watch.ElapsedMilliseconds > 8)
            {
                LogLineSafe(
                    $"<color=#FFAA00>[SVNManager]</color> ApplyLoadedProjectSettingsToUI " +
                    $"prefs+clear {watch.ElapsedMilliseconds} ms");
            }

            // FIX: synchronizacja 9 pol TMP w jednej akcji dispatchera
            // kosztowala okolo 17 ms. Kazdy panel idzie teraz w osobnej
            // akcji, wiec layout TMP przebudowuje sie w trzech klatkach
            // po kilka ms zamiast w jednej.
            UnityMainThreadDispatcher.Enqueue(() =>
                SyncConnectionPanel(ConnectionPanel.Settings,
                    repoUrlSnapshot, workingDirSnapshot, keySnapshot, snapshotApplying));

            UnityMainThreadDispatcher.Enqueue(() =>
                SyncConnectionPanel(ConnectionPanel.Checkout,
                    repoUrlSnapshot, workingDirSnapshot, keySnapshot, snapshotApplying));

            UnityMainThreadDispatcher.Enqueue(() =>
                SyncConnectionPanel(ConnectionPanel.Load,
                    repoUrlSnapshot, workingDirSnapshot, keySnapshot, snapshotApplying));
        }

        private enum ConnectionPanel { Settings, Checkout, Load }

        private void SyncConnectionPanel(
            ConnectionPanel panel,
            string repoUrl,
            string workingDirValue,
            string key,
            bool snapshotApplying)
        {
            if (!IsAliveAndActive || svnUI == null) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();

            _isApplyingSnapshot = true;
            try
            {
                switch (panel)
                {
                    case ConnectionPanel.Settings:
                        SyncInputField(svnUI.SettingsRepoUrlInput, repoUrl);
                        SyncInputField(svnUI.SettingsWorkingDirInput, workingDirValue);
                        SyncInputField(svnUI.SettingsSshKeyPathInput, key);
                        break;

                    case ConnectionPanel.Checkout:
                        SyncInputField(svnUI.CheckoutRepoUrlInput, repoUrl);
                        SyncInputField(svnUI.CheckoutDestFolderInput, workingDirValue);
                        SyncInputField(svnUI.CheckoutPrivateKeyInput, key);
                        break;

                    case ConnectionPanel.Load:
                        SyncInputField(svnUI.LoadRepoUrlInput, repoUrl);
                        SyncInputField(svnUI.LoadDestFolderInput, workingDirValue);
                        SyncInputField(svnUI.LoadPrivateKeyInput, key);
                        break;
                }
            }
            finally
            {
                _isApplyingSnapshot = snapshotApplying;
            }

            watch.Stop();
            if (watch.ElapsedMilliseconds > 8)
            {
                LogLineSafe(
                    $"<color=#FFAA00>[SVNManager]</color> SyncConnectionPanel {panel} " +
                    $"{watch.ElapsedMilliseconds} ms");
            }
        }

        private static void SyncInputField(TMP_InputField field, string value)
        {
            if (field == null) return;
            string target = value ?? string.Empty;
            if (!string.Equals(field.text, target, StringComparison.Ordinal))
                field.SetTextWithoutNotify(target);
        }

        private async Task InitializeActiveProject(SVNProject project)
        {
            if (!IsAliveAndActive) return;

            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            var stepWatch = System.Diagnostics.Stopwatch.StartNew();

            await TryAutoSwitchToTrunkAsync().ConfigureAwait(false);
            stepWatch.Stop();
            long trunkMs = stepWatch.ElapsedMilliseconds;
            if (!IsAliveAndActive) return;

            var cacheWatch = System.Diagnostics.Stopwatch.StartNew();

            // FIX: project.repoUrl nie persystuje sie miedzy startami,
            // wiec URL trzymamy w SVNPrefs, jak nazwe uzytkownika.
            if (string.IsNullOrWhiteSpace(RepositoryUrl) &&
                TryLoadCachedRepoUrl(WorkingDir, out string cachedRepoUrl))
            {
                RepositoryUrl = cachedRepoUrl;
                LogPerfSafe($"[PERF] InitializeActiveProject repoUrl from cache: {RepositoryUrl}");
            }

            bool repoUrlKnown = !string.IsNullOrWhiteSpace(RepositoryUrl);
            bool needUser = string.IsNullOrEmpty(CurrentUserName) || CurrentUserName == "Unknown";
            bool userFromCache = false;
            bool userCacheFresh = false;

            if (needUser)
            {
                userFromCache = TryLoadCachedUserName(WorkingDir, out userCacheFresh);
                if (userFromCache)
                    needUser = false;
            }

            cacheWatch.Stop();
            long cacheMs = cacheWatch.ElapsedMilliseconds;

            var barModule = GetModule<SVNBar>();

            async Task<long> TimedAsync(Func<Task> action)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await action().ConfigureAwait(false);
                watch.Stop();
                return watch.ElapsedMilliseconds;
            }

            string repoMode = needUser ? "repo+user-combined" : "repo-pending";
            Task<long> userTask;

            if (needUser)
            {
                userTask = TimedAsync(async () =>
                {
                    try
                    {
                        await RefreshRepositoryInfoAndUserAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        LogErrorOutputSafe($"[SVN Init] Repository info + user failed: {ex.Message}");
                    }
                });

                string userDirSnapshot = WorkingDir;
                _ = userTask.ContinueWith(
                    _ => PersistCachedUserName(userDirSnapshot),
                    TaskScheduler.Default);
            }
            else
            {
                userTask = Task.FromResult(0L);
            }

            async Task<long> BarAsync()
            {
                try { await userTask.ConfigureAwait(false); }
                catch { }

                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    if (barModule != null && IsAliveAndActive)
                    {
                        await barModule.ShowProjectInfo(project, WorkingDir).ConfigureAwait(false);

                        if (IsAliveAndActive && ApplyInterruptedRevisionCorrection())
                        {
                            UnityMainThreadDispatcher.Enqueue(() =>
                            {
                                if (!IsAliveAndActive || CurrentSnapshot == null) return;
                                barModule.RenderSnapshot(CurrentSnapshot);
                            });
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogErrorOutputSafe($"[SVN Init] Bar info failed: {ex.Message}");
                }
                watch.Stop();
                return watch.ElapsedMilliseconds;
            }

            async Task<long> StatusAsync()
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await RefreshStatus(force: true, skipBarInfo: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogErrorOutputSafe($"[SVN Init] Initial status refresh failed: {ex.Message}");
                }
                watch.Stop();
                return watch.ElapsedMilliseconds;
            }

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive || svnUI?.TreeDisplay == null) return;
                SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "<i>Loading changes...</i>", "TREE", append: false);
            });

            long preMs = totalWatch.ElapsedMilliseconds;

            // FIX: BarAsync() i StatusAsync() wywolane wprost robily
            // synchroniczne poczatki szeregowo na tym watku, okolo
            // 62 + 16 ms, zanim status w ogole wystartowal proces svn.
            // Task.Run puszcza oba poczatki rownolegle na threadpoolu.
            // Status pierwszy, bo execute procesu to najdluzszy odcinek.
            var createWatch = System.Diagnostics.Stopwatch.StartNew();
            Task<long> statusTask = Task.Run(StatusAsync);
            Task<long> barTask = Task.Run(BarAsync);
            createWatch.Stop();
            long createMs = createWatch.ElapsedMilliseconds;

            Task<long> repoTask;
            if (needUser)
            {
                repoTask = userTask;
            }
            else if (repoUrlKnown)
            {
                // URL z projektu albo cache. Po barze synchronizacja ze
                // snapshotem wykrywa zewnetrzny switch WC bez osobnego info.
                repoMode = "repo-known+snapshot-sync";
                repoTask = TimedAsync(async () =>
                {
                    try { await barTask.ConfigureAwait(false); }
                    catch { }

                    if (!IsAliveAndActive) return;
                    TryFillRepositoryUrlFromSnapshot();
                });
            }
            else
            {
                repoMode = "repo-after-bar";
                repoTask = TimedAsync(async () =>
                {
                    try { await barTask.ConfigureAwait(false); }
                    catch { }

                    if (!IsAliveAndActive) return;

                    if (!string.IsNullOrWhiteSpace(RepositoryUrl) ||
                        TryFillRepositoryUrlFromSnapshot())
                    {
                        return;
                    }

                    try
                    {
                        await RefreshRepositoryInfo().ConfigureAwait(false);
                        PersistCachedRepoUrl(WorkingDir);

                        if (CurrentProject != null &&
                            string.IsNullOrWhiteSpace(CurrentProject.repoUrl) &&
                            !string.IsNullOrWhiteSpace(RepositoryUrl))
                        {
                            CurrentProject.repoUrl = RepositoryUrl;
                        }
                    }
                    catch (Exception ex)
                    {
                        LogErrorOutputSafe($"[SVN Init] Repository info failed: {ex.Message}");
                    }
                });
            }

            long repoMs = await repoTask.ConfigureAwait(false);
            long userMs = await userTask.ConfigureAwait(false);
            long barMs = await barTask.ConfigureAwait(false);
            long statusMs = await statusTask.ConfigureAwait(false);

            totalWatch.Stop();
            LogPerfSafe($"[PERF] InitializeActiveProject total={totalWatch.ElapsedMilliseconds} ms, " +
                        $"trunk={trunkMs} ms, cache={cacheMs} ms, pre={preMs} ms, create={createMs} ms, " +
                        $"repoWait={repoMs} ms, user={userMs} ms, " +
                        $"bar={barMs} ms, status={statusMs} ms, userCache={userFromCache}, " +
                        $"userCacheFresh={userCacheFresh}, parallel={repoMode}+bar+status(taskrun)");

            if (!IsAliveAndActive) return;

            CancellationToken lifetimeToken = _lifetimeCts.Token;
            string expectedDir = WorkingDir;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(2500, lifetimeToken).ConfigureAwait(false);

                    if (!IsAliveAndActive || string.IsNullOrEmpty(WorkingDir) || IsUpdateRunning) return;
                    if (!string.Equals(WorkingDir, expectedDir, StringComparison.OrdinalIgnoreCase)) return;

                    var statusModule = GetModule<SVNStatus>();
                    if (statusModule == null) return;

                    var data = statusModule.GetCurrentData();
                    if (data == null || data.Count == 0)
                    {
                        LogOutputSafe(
                            $"<color={SVNColors.Warning}>[SVN Init] Changes tree still empty after load, retrying status refresh.</color>");
                        await RefreshStatus(force: true).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    LogErrorOutputSafe($"[SVN Init] Safety-net refresh failed: {ex.Message}");
                }
            }, lifetimeToken);

            if (userFromCache && !userCacheFresh)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(8000, lifetimeToken).ConfigureAwait(false);

                        var waitWatch = System.Diagnostics.Stopwatch.StartNew();
                        while (IsAliveAndActive &&
                               SvnRunner.ActiveOperationsCount > 0 &&
                               waitWatch.ElapsedMilliseconds < 15000)
                        {
                            await Task.Delay(250, lifetimeToken).ConfigureAwait(false);
                        }

                        if (!IsAliveAndActive || IsUpdateRunning) return;
                        if (!string.Equals(WorkingDir, expectedDir, StringComparison.OrdinalIgnoreCase)) return;

                        await RefreshRepositoryInfoAndUserAsync(keepExistingOnFailure: true).ConfigureAwait(false);

                        if (IsAliveAndActive &&
                            string.Equals(WorkingDir, expectedDir, StringComparison.OrdinalIgnoreCase))
                        {
                            PersistCachedUserName(expectedDir);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        LogErrorOutputSafe($"[SVN Init] Cached user revalidation failed: {ex.Message}");
                    }
                }, lifetimeToken);
            }
        }

        private bool TryFillRepositoryUrlFromSnapshot()
        {
            var snapshot = CurrentSnapshot;
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Url))
                return false;
            if (string.IsNullOrWhiteSpace(WorkingDir) ||
                string.IsNullOrWhiteSpace(snapshot.WorkingDir))
                return false;

            string anchor = snapshot.WorkingDir.Replace('/', '\\').TrimEnd('\\');
            string work = WorkingDir.Replace('/', '\\').TrimEnd('\\');
            string url = snapshot.Url.TrimEnd('/');

            string resolvedUrl;
            if (string.Equals(anchor, work, StringComparison.OrdinalIgnoreCase))
            {
                resolvedUrl = url;
            }
            else if (work.StartsWith(anchor + "\\", StringComparison.OrdinalIgnoreCase))
            {
                string relative = work.Substring(anchor.Length + 1).Replace('\\', '/');
                resolvedUrl = url + "/" + Uri.EscapeUriString(relative);
            }
            else
            {
                return false;
            }

            if (!string.Equals(RepositoryUrl, resolvedUrl, StringComparison.OrdinalIgnoreCase))
            {
                RepositoryUrl = resolvedUrl;
                LogPerfSafe($"[PERF] InitializeActiveProject repoUrl from bar snapshot: {RepositoryUrl}");
            }

            PersistCachedRepoUrl(WorkingDir);

            if (CurrentProject != null && string.IsNullOrWhiteSpace(CurrentProject.repoUrl))
                CurrentProject.repoUrl = RepositoryUrl;

            return true;
        }

        private static string CachedRepoUrlKey(string workingDir)
        {
            unchecked
            {
                uint hash = 2166136261u;
                string normalized = (workingDir ?? string.Empty).Replace('/', '\\').ToLowerInvariant();
                foreach (char c in normalized)
                {
                    hash ^= c;
                    hash *= 16777619u;
                }
                return "SVN_CachedRepoUrl_" + hash.ToString("X8", CultureInfo.InvariantCulture);
            }
        }

        private bool TryLoadCachedRepoUrl(string workingDir, out string repoUrl)
        {
            repoUrl = null;
            try
            {
                string cached = SVNPrefs.GetString(CachedRepoUrlKey(workingDir), string.Empty);
                if (!string.IsNullOrWhiteSpace(cached) && cached.Contains("://"))
                {
                    repoUrl = cached.Trim();
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void PersistCachedRepoUrl(string workingDir)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(RepositoryUrl) &&
                    RepositoryUrl.Contains("://"))
                {
                    SVNPrefs.SetString(CachedRepoUrlKey(workingDir), RepositoryUrl.Trim());
                }
            }
            catch { }
        }

        private static string CachedUserNameKey(string workingDir)
        {
            string norm = (workingDir ?? string.Empty)
                .Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            return "SVN_CachedUserName_" + norm;
        }

        private bool TryLoadCachedUserName(string workingDir, out bool fresh)
        {
            fresh = false;
            try
            {
                string cached = SVNPrefs.GetString(CachedUserNameKey(workingDir), string.Empty);
                if (string.IsNullOrWhiteSpace(cached))
                    return false;

                string name = cached.Trim();
                int sep = name.LastIndexOf('|');
                if (sep > 0 &&
                    long.TryParse(name.Substring(sep + 1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out long ticks))
                {
                    fresh = DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)
                            < TimeSpan.FromHours(24);
                    name = name.Substring(0, sep).Trim();
                }

                if (!string.IsNullOrWhiteSpace(name) &&
                    name != "Unknown" &&
                    name != "Detecting...")
                {
                    currentUserName = name;
                    return true;
                }
            }
            catch { }

            return false;
        }

        private void PersistCachedUserName(string workingDir)
        {
            try
            {
                string name = currentUserName;
                if (!string.IsNullOrWhiteSpace(name) &&
                    name != "Unknown" &&
                    name != "Detecting...")
                {
                    SVNPrefs.SetString(
                        CachedUserNameKey(workingDir),
                        name.Trim() + "|" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch { }
        }

        private async Task RefreshRepositoryInfoAndUserAsync(bool keepExistingOnFailure = false)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string previousUserName = currentUserName;
            bool hasPrevious = !string.IsNullOrWhiteSpace(previousUserName) &&
                               previousUserName != "Unknown" &&
                               previousUserName != "Detecting...";

            if (string.IsNullOrEmpty(WorkingDir))
            {
                if (!keepExistingOnFailure || !hasPrevious)
                    currentUserName = "Unknown";
                return;
            }

            if (!SVNAssetLocator.IsWorkingCopy(WorkingDir))
            {
                if (!keepExistingOnFailure || !hasPrevious)
                    currentUserName = Environment.UserName.ToLowerInvariant();
                watch.Stop();
                LogPerfSafe($"[PERF] AutoDetectSvnUser source=env {watch.ElapsedMilliseconds} ms");
                return;
            }

            if (!keepExistingOnFailure)
                currentUserName = "Detecting...";

            try
            {
                CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
                string xmlOutput = await SvnRunner.RunAsync("info --xml", WorkingDir, false, token).ConfigureAwait(false);

                string diskUrl = null;
                try
                {
                    var doc = XDocument.Parse(xmlOutput ?? string.Empty);
                    foreach (var urlElement in doc.Descendants("url"))
                    {
                        diskUrl = urlElement.Value?.Trim();
                        break;
                    }
                }
                catch { }

                if (!string.IsNullOrEmpty(diskUrl) && IsAliveAndActive)
                {
                    string projectUrl = (CurrentProject?.repoUrl ?? string.Empty).Trim();

                    if (!string.IsNullOrEmpty(projectUrl) &&
                        !string.Equals(
                            projectUrl.TrimEnd('/'),
                            diskUrl.TrimEnd('/'),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        LogLineSafe(
                            $"<color=#FFAA00>[SVN]</color> Working copy reports '{diskUrl}', " +
                            $"project saved '{projectUrl}'. Keeping PROJECT URL.");

                        UnityMainThreadDispatcher.Enqueue(() =>
                        {
                            if (!IsAliveAndActive) return;
                            SynchronizeConnectionSettings(SettingsSource.None, url: projectUrl);
                        });
                    }
                    else if (!string.Equals(
                            (RepositoryUrl ?? string.Empty).TrimEnd('/'),
                            diskUrl.TrimEnd('/'),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        RepositoryUrl = diskUrl;
                        UnityMainThreadDispatcher.Enqueue(() =>
                        {
                            if (!IsAliveAndActive) return;
                            SynchronizeConnectionSettings(SettingsSource.None, url: diskUrl);
                        });
                    }
                }

                string detected = SVNAssetLocator.ExtractUserFromUrl(xmlOutput);
                if (!string.IsNullOrEmpty(detected))
                {
                    currentUserName = detected;
                    watch.Stop();
                    LogPerfSafe($"[PERF] AutoDetectSvnUser source=info-combined {watch.ElapsedMilliseconds} ms");
                    return;
                }

                string authOutput = await SvnRunner.RunAsync("auth", WorkingDir, false, token).ConfigureAwait(false);
                using var reader = new StringReader(authOutput ?? string.Empty);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("Username:", StringComparison.Ordinal))
                    {
                        currentUserName = trimmed.Substring("Username:".Length).Trim();
                        watch.Stop();
                        LogPerfSafe($"[PERF] AutoDetectSvnUser source=auth {watch.ElapsedMilliseconds} ms");
                        return;
                    }
                }
            }
            catch { }

            currentUserName = keepExistingOnFailure && hasPrevious
                ? previousUserName
                : Environment.UserName.ToLowerInvariant();
            watch.Stop();
            LogPerfSafe($"[PERF] AutoDetectSvnUser source=env-fallback {watch.ElapsedMilliseconds} ms");
        }

        private async Task TryAutoSwitchToTrunkAsync()
        {
            if (!IsAliveAndActive) return;

            string repoRoot = GetRepoRoot();
            if (string.IsNullOrEmpty(RepositoryUrl) || string.IsNullOrEmpty(repoRoot)) return;
            if (!RepositoryUrl.TrimEnd('/').Equals(repoRoot.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return;

            if (!autoSwitchRootCheckoutToTrunk)
            {
                LogOutputSafe("<color=#00E5FF>[SVN Init] Working copy is rooted at repository root. Auto-switch to /trunk is disabled (enable in SVNManager inspector).</color>");
                return;
            }

            CancellationToken token = _lifetimeCts.Token;

            try
            {
                string localStatus = await SvnRunner.RunAsync("status", WorkingDir, false, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(localStatus))
                {
                    LogOutputSafe("<color=#8B0000>>[SVN Init] Root checkout has local changes — auto-switch to /trunk skipped.</color>");
                    return;
                }
            }
            catch
            {
                return;
            }

            string trunkUrl = $"{repoRoot}/trunk";
            try
            {
                await SvnRunner.RunAsync($"ls \"{trunkUrl}\" --depth empty", WorkingDir, false, token).ConfigureAwait(false);
            }
            catch
            {
                LogOutputSafe("<color=#8B0000>>[SVN Init] Repository has no /trunk — auto-switch skipped.</color>");
                return;
            }

            LogOutputSafe($"<color=#00CCFF>[SVN Init] Switching root checkout to {trunkUrl}...</color>");
            try
            {
                await SvnRunner.RunAsync($"switch \"{trunkUrl}\" \"{WorkingDir}\" --non-interactive", WorkingDir, false, token).ConfigureAwait(false);
                RepositoryUrl = trunkUrl;
                LogOutputSafe("<color=green>[SVN Init] Switch to /trunk completed.</color>");
            }
            catch (Exception ex)
            {
                LogErrorOutputSafe($"[SVN Init] Auto-switch to /trunk failed: {ex.Message}");
            }
        }

        public void SetActiveProject(SVNProject project)
        {
            if (project == null || !IsAliveAndActive) return;

            _ = LoadAndNotifyAsync(project).ContinueWith(t =>
            {
                if (t.IsFaulted && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[SetActiveProject] Failed: {t.Exception?.InnerException?.Message}");
            }, TaskScheduler.Default);
        }

        private async Task LoadAndNotifyAsync(SVNProject project)
        {
            bool loaded = await LoadProject(project).ConfigureAwait(false);
            if (!loaded || !IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                CurrentProject = project;
                InvokeProjectChangedSubscribers(project);
            });
        }

        public void RaiseProjectChanged(SVNProject project)
        {
            if (!IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(() => InvokeProjectChangedSubscribers(project));
        }

        private void InvokeProjectChangedSubscribers(SVNProject project)
        {
            if (!IsAliveAndActive) return;

            var handlers = OnProjectChanged?.GetInvocationList();
            if (handlers == null) return;

            // TEST maska bitowa: bit i = pomin handler i
            // 1=BranchTag, 2=Merge, 4=Status, 8=RepoBrowser, 16=AutoLock
            // 31 = wszystkie, 0 = normalnie
            const int skipMask = 0; // test A: pomin BranchTag + Merge

            var names = new string[handlers.Length];
            for (int i = 0; i < handlers.Length; i++)
            {
                var d = (Action<SVNProject>)handlers[i];
                names[i] = (d.Method.DeclaringType?.Name + "." + d.Method.Name)
                    .Replace('<', '[').Replace('>', ']');
            }

            LogPerfSafe($"[PERF] OnProjectChanged dispatch handlers={handlers.Length}: " +
                        string.Join(", ", names));

            for (int i = 0; i < handlers.Length; i++)
            {
                var captured = (Action<SVNProject>)handlers[i];

                if ((skipMask & (1 << i)) != 0)
                {
                    LogPerfSafe($"[PERF] OnProjectChanged SKIPPED [{i}] {names[i]}");
                    continue;
                }

                UnityMainThreadDispatcher.Enqueue(() =>
                    InvokeProjectChangedHandler(captured, project));
            }
        }

        private void InvokeProjectChangedHandler(Action<SVNProject> handler, SVNProject project)
        {
            if (!IsAliveAndActive) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                handler.Invoke(project);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVNManager] OnProjectChanged handler: {ex.Message}");
            }
            watch.Stop();

            string name = (handler.Method.DeclaringType?.Name + "." + handler.Method.Name)
                .Replace('<', '[').Replace('>', ']');
            LogPerfSafe($"[PERF] OnProjectChanged {name} sync {watch.ElapsedMilliseconds} ms");
        }

        public void RaiseSnapshotChanged(SVNProjectInfoSnapshot snapshot)
        {
            if (!IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(() => InvokeSnapshotChangedSubscribers(snapshot));
        }

        private void InvokeSnapshotChangedSubscribers(SVNProjectInfoSnapshot snapshot)
        {
            if (!IsAliveAndActive) return;

            var handlers = OnSnapshotChanged?.GetInvocationList();
            if (handlers == null) return;

            foreach (var handler in handlers)
            {
                var captured = (Action<SVNProjectInfoSnapshot>)handler;
                UnityMainThreadDispatcher.Enqueue(() =>
                    InvokeSnapshotChangedHandler(captured, snapshot));
            }
        }

        private void InvokeSnapshotChangedHandler(
            Action<SVNProjectInfoSnapshot> handler, SVNProjectInfoSnapshot snapshot)
        {
            if (!IsAliveAndActive) return;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                handler.Invoke(snapshot);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVNManager] OnSnapshotChanged handler: {ex.Message}");
            }
            watch.Stop();

            if (watch.ElapsedMilliseconds > 4)
            {
                string name = (handler.Method.DeclaringType?.Name + "." + handler.Method.Name)
                    .Replace('<', '[').Replace('>', ']');
                LogLineSafe(
                    $"<color=#FFAA00>[SVNManager]</color> OnSnapshotChanged " +
                    $"{name} {watch.ElapsedMilliseconds} ms");
            }
        }

        private void SyncUIToCurrentState()
        {
            if (svnUI == null) return;

            SynchronizeConnectionSettings(SettingsSource.None,
                url: RepositoryUrl,
                workingDirValue: WorkingDir,
                key: CurrentKey);

            svnUI.SettingsMergeToolPathInput?.SetTextWithoutNotify(MergeToolPath);
            svnUI.SettingsResolveToolPathInput?.SetTextWithoutNotify(ResolveToolPath);
            svnUI.SettingsDiffToolPathInput?.SetTextWithoutNotify(DiffToolPath);
            svnUI.SettingsBlameToolPathInput?.SetTextWithoutNotify(BlameToolPath);
        }

        public void ApplySettingsSnapshot()
        {
            if (svnUI == null) return;

            bool prev = _isApplyingSnapshot;
            _isApplyingSnapshot = true;
            try
            {
                SyncUIToCurrentState();
            }
            finally
            {
                _isApplyingSnapshot = prev;
            }
        }

        private string CleanPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            var sb = new StringBuilder(path.Length);
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (!char.IsControl(c) && c != '\u00A0' && c != '\u200B')
                    sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        public async Task RefreshStatus(bool force = false, bool skipBarInfo = false)
        {
            if (!IsAliveAndActive || string.IsNullOrEmpty(WorkingDir)) return;

            if (!Directory.Exists(WorkingDir) || !SVNAssetLocator.IsWorkingCopy(WorkingDir))
            {
                LogOutputSafe($"<color={SVNColors.Error}>[SVN] Working copy is missing, status refresh skipped.</color>");
                string missingName = CurrentProject?.projectName;
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    GetModule<SVNBar>()?.ShowNoWorkingCopy(missingName);
                });
                return;
            }

            if (IsProcessing && !force) return;
            if (IsUpdateRunning) return;

            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _refreshStatusCts, newCts);
            ScheduleCancelAndDispose(oldCts);

            CancellationToken token = newCts.Token;
            var totalWatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                GetModule<SVNStatus>()?.CancelCurrentRefresh();

                var statusModule = GetModule<SVNStatus>();
                if (statusModule == null) return;

                var executeWatch = System.Diagnostics.Stopwatch.StartNew();
                await statusModule.ExecuteRefreshWithAutoExpand(force: force).ConfigureAwait(false);
                executeWatch.Stop();
                if (!IsAliveAndActive || token.IsCancellationRequested) return;

                var postWatch = System.Diagnostics.Stopwatch.StartNew();
                await PostProcessStatus(skipBarInfo).ConfigureAwait(false);
                postWatch.Stop();
                if (!IsAliveAndActive || token.IsCancellationRequested) return;

                totalWatch.Stop();
                LogPerfSafe($"[PERF] RefreshStatus total={totalWatch.ElapsedMilliseconds} ms, " +
                            $"execute={executeWatch.ElapsedMilliseconds} ms, " +
                            $"postProcess={postWatch.ElapsedMilliseconds} ms, force={force}");

                LogLineSafe($"<color={SVNColors.Success}>Status updated successfully.</color>", false);

                if (!IsUpdateRunning && Interlocked.Exchange(ref _isUpdatingSize, 1) == 0)
                {
                    string dirSnapshot = WorkingDir;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var bar = GetModule<SVNBar>();
                            if (bar != null && CurrentSnapshot != null && !token.IsCancellationRequested && IsAliveAndActive)
                            {
                                var sizes = await bar.GetSizesWithCacheAsync(dirSnapshot, token).ConfigureAwait(false);

                                if (token.IsCancellationRequested || IsUpdateRunning || !IsAliveAndActive) return;

                                UnityMainThreadDispatcher.Enqueue(() =>
                                {
                                    if (!IsAliveAndActive || CurrentSnapshot == null || IsUpdateRunning) return;

                                    CurrentSnapshot.WorkingCopySize = sizes.WorkingSize;
                                    CurrentSnapshot.RepoTotalSize = sizes.TotalSize;

                                    bar.RenderSnapshot(CurrentSnapshot);
                                });
                            }
                        }
                        catch { }
                        finally { Interlocked.Exchange(ref _isUpdatingSize, 0); }
                    }, token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { LogErrorOutputSafe($"[SVN] Refresh Error: {e.Message}"); }
        }

        private async Task PostProcessStatus(bool skipBarInfo = false)
        {
            if (!IsAliveAndActive) return;

            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            long conflictMs = 0;
            long updateMs = 0;

            var statusDict = CurrentStatusDict;
            bool hasConflict = false;
            if (statusDict != null)
            {
                foreach (var kvp in statusDict)
                {
                    string st = kvp.Value.status;
                    if (!string.IsNullOrEmpty(st) && st.IndexOf('C', StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hasConflict = true;
                        break;
                    }
                }
            }

            if (hasConflict)
            {
                var conflictWatch = System.Diagnostics.Stopwatch.StartNew();
                LogErrorOutputSafe("[SVN] Conflicts detected! Opening Resolve panel.");

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    panelHandler?.Button_OpenResolve();
                });

                var resolveModule = GetModule<SVNResolve>();
                if (resolveModule != null)
                    await resolveModule.RefreshConflictUI().ConfigureAwait(false);

                conflictWatch.Stop();
                conflictMs = conflictWatch.ElapsedMilliseconds;
            }

            if (!skipBarInfo)
            {
                var updateWatch = System.Diagnostics.Stopwatch.StartNew();
                await UpdateStatus().ConfigureAwait(false);
                updateWatch.Stop();
                updateMs = updateWatch.ElapsedMilliseconds;
            }

            // Kolorowanie lockow to kosmetyka UI, idzie w tle bez awaitowania.
            _ = RefreshLocksSafe();

            totalWatch.Stop();
            LogPerfSafe($"[PERF] PostProcessStatus total={totalWatch.ElapsedMilliseconds} ms, " +
                        $"conflict={conflictMs} ms, updateStatus={updateMs} ms, " +
                        $"skipBarInfo={skipBarInfo}, refreshLocks=background");
        }

        public async Task UpdateStatus()
        {
            if (IsUpdateRunning || !IsAliveAndActive) return;

            var barModule = GetModule<SVNBar>();
            if (barModule != null && CurrentProject != null)
            {
                await barModule.ShowProjectInfo(CurrentProject, WorkingDir, isRefreshing: false).ConfigureAwait(false);
                if (!IsAliveAndActive) return;

                if (ApplyInterruptedRevisionCorrection())
                {
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!IsAliveAndActive || CurrentSnapshot == null) return;
                        barModule.RenderSnapshot(CurrentSnapshot);
                    });
                }
            }
        }

        private void OnSvnProcessingChanged(bool isProcessing)
        {
            if (Volatile.Read(ref _isDestroyed) == 1) return;
            IsProcessing = isProcessing;
        }

        private async Task RefreshLocksSafe()
        {
            if (!IsAliveAndActive) return;

            if (Interlocked.Exchange(ref _locksRefreshRunning, 1) == 1)
                return;

            const int LockFetchDelayMs = 600;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var statusModule = GetModule<SVNStatus>();
                if (statusModule == null)
                    return;

                string root = WorkingDir;
                if (string.IsNullOrEmpty(root) || !IsAliveAndActive)
                    return;

                Dictionary<string, SVNLockDetails> lockDict;
                bool fromCache = statusModule.TryGetCachedLocks(root, out lockDict);
                long fetchMs = 0;

                if (!fromCache)
                {
                    // FIX: kolorowanie lockow nie moze zajmowac kolejki svn
                    // przed handlerami OnProjectChanged. To kosmetyka.
                    await Task.Delay(LockFetchDelayMs).ConfigureAwait(false);
                    if (!IsAliveAndActive ||
                        !string.Equals(WorkingDir, root, StringComparison.OrdinalIgnoreCase))
                        return;

                    var fetchWatch = System.Diagnostics.Stopwatch.StartNew();
                    var (ok, fetched, error) = await statusModule.TryGetLocksAsync(root).ConfigureAwait(false);
                    fetchWatch.Stop();
                    fetchMs = fetchWatch.ElapsedMilliseconds;

                    if (!ok)
                    {
                        // Blad pobrania to nie jest zero lockow.
                        // Stare kolory zostaja.
                        LogLineSafe($"<color=#FFAA00>[SVNManager]</color> RefreshLocksSafe fetch failed: {error}");
                        return;
                    }

                    lockDict = fetched;
                }

                if (lockDict == null)
                    lockDict = new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);

                if (!IsAliveAndActive ||
                    !string.Equals(WorkingDir, root, StringComparison.OrdinalIgnoreCase))
                    return;

                var capturedLocks = lockDict;

                // FIX: kolory nakladane na main threadzie razem z renderem.
                // Wczesniej watek tla mutowal elementy, gdy main thread
                // liczyl z nich fingerprint do renderu.
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    if (!string.Equals(WorkingDir, root, StringComparison.OrdinalIgnoreCase)) return;

                    var data = statusModule.GetCurrentData();
                    if (data == null || data.Count == 0) return;

                    if (statusModule.ApplyLockColors(data, capturedLocks))
                        statusModule.RefreshVisibleUIOnly();
                });

                watch.Stop();
                LogPerfSafe($"[PERF] RefreshLocksSafe {(fromCache ? "cache" : "background")} " +
                            $"{watch.ElapsedMilliseconds} ms, fetch={fetchMs} ms, locks={lockDict.Count}");
            }
            catch (Exception e)
            {
                LogErrorOutputSafe($"[SVN] RefreshLocksSafe failed: {e.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _locksRefreshRunning, 0);
            }
        }

        public async Task PollRepositoryStateAsync()
        {
            if (!IsAliveAndActive || string.IsNullOrEmpty(WorkingDir)) return;
            if (!Directory.Exists(WorkingDir)) return;
            if (IsProcessing || IsUpdateRunning) return;
            if (mainUIPanel != null && !mainUIPanel.activeInHierarchy) return;

            try
            {
                var lockModule = GetModule<SVNLock>();
                if (lockModule != null)
                    await lockModule.RefreshLockCacheAsync(true).ConfigureAwait(false);

                RaiseRepositoryStateChanged();
            }
            catch { }
        }

        private async Task FocusRefreshAsync()
        {
            if (!IsAliveAndActive) return;
            if (mainUIPanel != null && !mainUIPanel.activeInHierarchy) return;
            if (IsProcessing || IsUpdateRunning) return;

            if (_cachedPoller != null)
                await _cachedPoller.CheckForRemoteCommitsAsync().ConfigureAwait(false);

            await PollRepositoryStateAsync().ConfigureAwait(false);

            if (IsAliveAndActive && !string.IsNullOrEmpty(WorkingDir))
                await RefreshStatus(force: false).ConfigureAwait(false);
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus || !IsAliveAndActive) return;
            if (Interlocked.CompareExchange(ref _focusRefreshRunning, 1, 0) != 0) return;

            if (Time.realtimeSinceStartup - _lastFocusRefreshTime < 10f)
            {
                Interlocked.Exchange(ref _focusRefreshRunning, 0);
                return;
            }

            _lastFocusRefreshTime = Time.realtimeSinceStartup;

            _ = FocusRefreshAsync().ContinueWith(t =>
            {
                Interlocked.Exchange(ref _focusRefreshRunning, 0);
                if (t.IsFaulted && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"Focus refresh failed: {t.Exception?.InnerException?.Message}");
            }, TaskScheduler.Default);
        }

        public async Task<string> RunSvn(string args)
        {
            CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
            string output = await SvnRunner.RunAsync(args, workingDir, token: token).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(output) && IsAliveAndActive)
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    SVNLogBridge.LogLine(output);
                });
            }

            return output;
        }

        public string ExtractPathFromStatusLine(string line, string statusChar)
        {
            const int prefixLength = 8;
            if (string.IsNullOrEmpty(line) || line.Length <= prefixLength) return null;
            if (!line.StartsWith(statusChar, StringComparison.Ordinal)) return null;

            return line.Substring(prefixLength).Trim().Replace("\t", string.Empty).Replace('\\', '/');
        }

        public async Task CancelBackgroundTasksAsync()
        {
            GetModule<SVNStatus>()?.CancelCurrentRefresh();
            try { _refreshStatusCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            await Task.Yield();
        }

        public void BroadcastWorkingDirChange(string path) =>
            SynchronizeConnectionSettings(SettingsSource.None, workingDirValue: path);

        public void BroadcastSshKeyChange(string newKeyPath) =>
            SynchronizeConnectionSettings(SettingsSource.None, key: newKeyPath);

        public void BroadcastUrlChange(string newUrl) =>
            SynchronizeConnectionSettings(SettingsSource.None, url: newUrl);

        public async Task RefreshRepositoryInfo()
        {
            if (!IsAliveAndActive || !SVNAssetLocator.IsWorkingCopy(WorkingDir)) return;

            CancellationToken token = _lifetimeCts.Token;
            string url = await SvnRunner.GetRepoUrlAsync(WorkingDir, token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(url) || !IsAliveAndActive) return;

            string diskUrl = url.Trim();
            string projectUrl = (CurrentProject?.repoUrl ?? string.Empty).Trim();

            if (!string.IsNullOrEmpty(projectUrl) &&
                !string.Equals(
                    projectUrl.TrimEnd('/'),
                    diskUrl.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase))
            {
                LogLineSafe(
                    $"<color=#FFAA00>[SVN]</color> Working copy reports '{diskUrl}', " +
                    $"project saved '{projectUrl}'. Keeping PROJECT URL.");

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    SynchronizeConnectionSettings(SettingsSource.None, url: projectUrl);
                });
                return;
            }

            if (string.Equals(
                    (RepositoryUrl ?? string.Empty).TrimEnd('/'),
                    diskUrl.TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase))
                return;

            RepositoryUrl = diskUrl;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                SynchronizeConnectionSettings(SettingsSource.None, url: diskUrl);
            });
        }

        public void ReplaceCurrentProject(SVNProject project)
        {
            if (project == null) return;
            CurrentProject = project;
        }

        private void SetupInputListeners()
        {
            if (svnUI == null) return;

            svnUI.SettingsRepoUrlInput?.onValueChanged.RemoveListener(OnSettingsRepoUrlChanged);
            svnUI.SettingsRepoUrlInput?.onValueChanged.AddListener(OnSettingsRepoUrlChanged);

            svnUI.SettingsSshKeyPathInput?.onValueChanged.RemoveListener(OnSettingsSshKeyPathChanged);
            svnUI.SettingsSshKeyPathInput?.onValueChanged.AddListener(OnSettingsSshKeyPathChanged);

            svnUI.SettingsWorkingDirInput?.onValueChanged.RemoveListener(OnSettingsWorkingDirChanged);
            svnUI.SettingsWorkingDirInput?.onValueChanged.AddListener(OnSettingsWorkingDirChanged);

            svnUI.CheckoutRepoUrlInput?.onValueChanged.RemoveListener(OnCheckoutRepoUrlChanged);
            svnUI.CheckoutRepoUrlInput?.onValueChanged.AddListener(OnCheckoutRepoUrlChanged);

            svnUI.CheckoutDestFolderInput?.onValueChanged.RemoveListener(OnCheckoutDestFolderChanged);
            svnUI.CheckoutDestFolderInput?.onValueChanged.AddListener(OnCheckoutDestFolderChanged);

            svnUI.CheckoutPrivateKeyInput?.onValueChanged.RemoveListener(OnCheckoutPrivateKeyChanged);
            svnUI.CheckoutPrivateKeyInput?.onValueChanged.AddListener(OnCheckoutPrivateKeyChanged);

            svnUI.LoadRepoUrlInput?.onValueChanged.RemoveListener(OnLoadRepoUrlChanged);
            svnUI.LoadRepoUrlInput?.onValueChanged.AddListener(OnLoadRepoUrlChanged);

            svnUI.LoadDestFolderInput?.onValueChanged.RemoveListener(OnLoadDestFolderChanged);
            svnUI.LoadDestFolderInput?.onValueChanged.AddListener(OnLoadDestFolderChanged);

            svnUI.LoadPrivateKeyInput?.onValueChanged.RemoveListener(OnLoadPrivateKeyChanged);
            svnUI.LoadPrivateKeyInput?.onValueChanged.AddListener(OnLoadPrivateKeyChanged);

            svnUI.SettingsMergeToolPathInput?.onValueChanged.RemoveListener(OnSettingsMergeToolPathChanged);
            svnUI.SettingsMergeToolPathInput?.onValueChanged.AddListener(OnSettingsMergeToolPathChanged);

            svnUI.SettingsResolveToolPathInput?.onValueChanged.RemoveListener(OnSettingsResolveToolPathChanged);
            svnUI.SettingsResolveToolPathInput?.onValueChanged.AddListener(OnSettingsResolveToolPathChanged);

            svnUI.SettingsDiffToolPathInput?.onValueChanged.RemoveListener(OnSettingsDiffToolPathChanged);
            svnUI.SettingsDiffToolPathInput?.onValueChanged.AddListener(OnSettingsDiffToolPathChanged);

            svnUI.SettingsBlameToolPathInput?.onValueChanged.RemoveListener(OnSettingsBlameToolPathChanged);
            svnUI.SettingsBlameToolPathInput?.onValueChanged.AddListener(OnSettingsBlameToolPathChanged);
        }

        private void OnSettingsRepoUrlChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Settings, url: v);
        }

        private void OnSettingsSshKeyPathChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Settings, key: v);
        }

        private void OnSettingsWorkingDirChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Settings, workingDirValue: v);
        }

        private void OnCheckoutRepoUrlChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Checkout, url: v);
        }

        private void OnCheckoutDestFolderChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Checkout, workingDirValue: v);
        }

        private void OnCheckoutPrivateKeyChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Checkout, key: v);
        }

        private void OnLoadRepoUrlChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Load, url: v);
        }

        private void OnLoadDestFolderChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Load, workingDirValue: v);
        }

        private void OnLoadPrivateKeyChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            SynchronizeConnectionSettings(SettingsSource.Load, key: v);
        }

        private void OnSettingsMergeToolPathChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            MergeToolPath = (v ?? string.Empty).Trim();
            DebounceSaveProject();
        }

        private void OnSettingsResolveToolPathChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            ResolveToolPath = (v ?? string.Empty).Trim();
            DebounceSaveProject();
        }

        private void OnSettingsDiffToolPathChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            DiffToolPath = (v ?? string.Empty).Trim();
            DebounceSaveProject();
        }

        private void OnSettingsBlameToolPathChanged(string v)
        {
            if (_ignoreSync || _isApplyingSnapshot) return;
            BlameToolPath = (v ?? string.Empty).Trim();
            DebounceSaveProject();
        }

        private void DebounceSaveProject()
        {
            if (Volatile.Read(ref _isDestroyed) == 1) return;

            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _saveProjectDebounceCts, newCts);
            ScheduleCancelAndDispose(oldCts);

            string workingDirSnapshot = WorkingDir;
            var token = newCts.Token;

            Task.Delay(500, token).ContinueWith(t =>
            {
                if (!t.IsCanceled && Volatile.Read(ref _isDestroyed) == 0)
                    UpdateProjectDataSnapshot(workingDirSnapshot);
            }, TaskScheduler.Default);
        }

        private void UpdateProjectDataSnapshot(string workingDirSnapshot)
        {
            if (string.IsNullOrWhiteSpace(workingDirSnapshot)) return;

            try
            {
                ProjectSettings.UpdateProject(workingDirSnapshot, p =>
                {
                    string oldAuto = SVNProjectNaming.BuildDisplayName(p.repoUrl, p.workingDir);
                    bool nameWasAuto = string.Equals(p.projectName, oldAuto, StringComparison.Ordinal);

                    if (!string.IsNullOrWhiteSpace(RepositoryUrl)) p.repoUrl = RepositoryUrl;
                    if (!string.IsNullOrWhiteSpace(CurrentKey)) p.privateKeyPath = CurrentKey;
                    if (!string.IsNullOrWhiteSpace(MergeToolPath)) p.mergeToolPath = MergeToolPath;
                    if (!string.IsNullOrWhiteSpace(DiffToolPath)) p.diffToolPath = DiffToolPath;
                    if (!string.IsNullOrWhiteSpace(ResolveToolPath)) p.resolveToolPath = ResolveToolPath;
                    if (!string.IsNullOrWhiteSpace(BlameToolPath)) p.blameToolPath = BlameToolPath;
                    if (!string.IsNullOrWhiteSpace(SshOptions)) p.sshOptions = SshOptions;

                    if (nameWasAuto)
                    {
                        string newAuto = SVNProjectNaming.BuildDisplayName(p.repoUrl, p.workingDir);
                        if (!string.IsNullOrWhiteSpace(newAuto))
                            p.projectName = newAuto;
                    }
                });
            }
            catch (Exception ex)
            {
                LogErrorOutputSafe($"[SVN] Save project failed: {ex.Message}");
            }
        }

        public async Task CatAndOpenFile(string relativePath, long revision)
        {
            if (string.IsNullOrEmpty(RepositoryUrl))
            {
                LogErrorOutputSafe("[SVN] Repository URL is missing. Cannot perform 'cat'.");
                return;
            }

            string tempPath = null;
            try
            {
                IsProcessing = true;
                LogLineSafe($"<b>[File]</b> Fetching r{revision}: {relativePath}...", append: true);

                string fileName = Path.GetFileName(relativePath);
                string tempFileName = $"r{revision}_{fileName}";
                string cacheFolder = Path.Combine(SVNPrefs.TemporaryCachePath, "SVN_Cache");

                if (!Directory.Exists(cacheFolder))
                    Directory.CreateDirectory(cacheFolder);

                tempPath = Path.Combine(cacheFolder, tempFileName);
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }

                string repoRoot = GetRepoRoot();
                string fullUrl = repoRoot + (relativePath.StartsWith("/") ? string.Empty : "/") + relativePath;

                string command = $"cat -r {revision} \"{fullUrl}\"";
                CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
                var (exitCode, error) = await SvnRunner.RunToFileAsync(command, WorkingDir, tempPath, token).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    LogErrorOutputSafe($"[SVN] Failed to fetch content for {relativePath} (code {exitCode}): {error?.Trim()}");
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    return;
                }

                CleanupOldCacheFiles(cacheFolder, "r*_");

                string absoluteTempPath = Path.GetFullPath(tempPath);

                if (!string.IsNullOrEmpty(MergeToolPath) && File.Exists(MergeToolPath))
                {
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo()
                        {
                            FileName = MergeToolPath,
                            Arguments = $"\"{absoluteTempPath}\"",
                            UseShellExecute = true
                        });

                        LogLineSafe($"<color=green>Opened in editor:</color> {tempFileName}", append: true);
                    }
                    catch (Exception ex)
                    {
                        LogErrorOutputSafe($"[SVN] Failed to open with MergeTool: {ex.Message}. Falling back to default.");
                        Application.OpenURL("file://" + absoluteTempPath.Replace("\\", "/"));
                    }
                }
                else
                {
                    Application.OpenURL("file://" + absoluteTempPath.Replace("\\", "/"));
                    LogLineSafe($"<color=yellow>Opened with default app:</color> {tempFileName} (No editor path set)", append: true);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                LogErrorOutputSafe($"[SVN] CatAndOpenFile error: {e.Message}");
            }
            finally
            {
                IsProcessing = false;
            }
        }

        private static void CleanupOldCacheFiles(string cacheFolder, string searchPattern)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);
                foreach (var file in Directory.EnumerateFiles(cacheFolder, searchPattern))
                {
                    try
                    {
                        if (File.GetCreationTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private void InitFileSystemWatcher()
        {
            if (Volatile.Read(ref _isDestroyed) == 1) return;
            if (Interlocked.Exchange(ref _restartingWatcher, 1) == 1) return;

            try
            {
                DisposeFileSystemWatcher();

                string path = WorkingDir;
                if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
                    return;

                var watcher = new FileSystemWatcher(path)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    InternalBufferSize = 1024 * 1024
                };

                watcher.Changed += OnDiskEvent;
                watcher.Created += OnDiskEvent;
                watcher.Deleted += OnDiskEvent;
                watcher.Renamed += OnDiskEvent;
                watcher.Error += OnWatcherError;

                _folderWatcher = watcher;
                _subscribedWatcher = watcher;

                watcher.EnableRaisingEvents = true;
                LogLineSafe($"[SVN Watcher] Started watching: {path} (1MB buffer)");
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVN Watcher] Failed to start: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _restartingWatcher, 0);
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string msg = e?.GetException()?.Message ?? "unknown error";

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _isDestroyed) == 1) return;
                LogErrorSafe($"[SVN Watcher] Buffer overflow/error: {msg}. Will restart after cooldown.");
            });

            var newRestart = new CancellationTokenSource();
            var oldRestart = Interlocked.Exchange(ref _watcherRestartCts, newRestart);
            ScheduleCancelAndDispose(oldRestart);

            Task.Delay(TimeSpan.FromSeconds(15), newRestart.Token)
                .ContinueWith(t =>
                {
                    if (!t.IsCanceled && Volatile.Read(ref _isDestroyed) == 0)
                    {
                        UnityMainThreadDispatcher.Enqueue(() =>
                        {
                            if (Volatile.Read(ref _isDestroyed) == 0)
                                InitFileSystemWatcher();
                        });
                    }
                }, TaskScheduler.Default);
        }

        public void DisposeFileSystemWatcher()
        {
            var watcher = Interlocked.Exchange(ref _folderWatcher, null);
            var subscribed = Interlocked.Exchange(ref _subscribedWatcher, null);
            var target = watcher ?? subscribed;

            if (target != null)
            {
                try { target.EnableRaisingEvents = false; } catch { }
                target.Changed -= OnDiskEvent;
                target.Created -= OnDiskEvent;
                target.Deleted -= OnDiskEvent;
                target.Renamed -= OnDiskEvent;
                target.Error -= OnWatcherError;
                try { target.Dispose(); } catch { }
            }
        }

        private void OnDiskEvent(object sender, FileSystemEventArgs e)
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || e == null) return;
            if (!string.IsNullOrEmpty(e.FullPath) && e.FullPath.IndexOf(".svn", StringComparison.OrdinalIgnoreCase) >= 0)
                return;

            Interlocked.Exchange(ref _lastDiskEventTimestamp, System.Diagnostics.Stopwatch.GetTimestamp());
            DiskChangesDetected = true;
        }

        private string GetSettingWithFallback(string projectValue, string playerPrefsKey)
        {
            string normalized = SVNAssetLocator.NormalizePath(projectValue);

            if (string.IsNullOrWhiteSpace(normalized))
                normalized = SVNPrefs.GetString(playerPrefsKey, string.Empty);

            return normalized;
        }

        private async Task<bool> VerifySvnClientInstalledAsync()
        {
            // FIX: --version przy kazdym starcie to spawn procesu przed
            // LoadProject. Swiezy cache (<24 h) pomija go calkowicie.
            try
            {
                string cached = SVNPrefs.GetString("SVN_CachedClientVersion", string.Empty);
                int sep = cached.LastIndexOf('|');
                if (sep > 0 &&
                    long.TryParse(cached.Substring(sep + 1), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out long ticks) &&
                    DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) < TimeSpan.FromHours(24))
                {
                    SvnClientAvailable = true;
                    LogPerfSafe($"[PERF] VerifySvnClient cache v{cached.Substring(0, sep)}");
                    return true;
                }
            }
            catch { }

            try
            {
                string version = await SvnRunner.RunAsync(
                    "--version --quiet",
                    Path.GetTempPath(),
                    retryOnLock: false,
                    token: CancellationToken.None).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(version))
                {
                    SvnClientAvailable = false;
                    ReportSvnClientMissing("svn --version returned empty output.");
                }
                else
                {
                    SvnClientAvailable = true;
                    LogOutputSafe($"<color=green>[SVN] SVN client detected: v{version.Trim()}</color>");
                    try
                    {
                        SVNPrefs.SetString(
                            "SVN_CachedClientVersion",
                            version.Trim() + "|" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
                    }
                    catch { }
                }
            }
            catch (System.ComponentModel.Win32Exception wex)
            {
                SvnClientAvailable = false;
                ReportSvnClientMissing(wex.Message);
            }
            catch (Exception ex)
            {
                SvnClientAvailable = false;
                LogErrorOutputSafe(
                    $"<color=#FF4444><b>[SVN] svn client check FAILED (client may be broken):</b></color>\n" +
                    $"Details: {ex.Message}\n" +
                    "Check your Subversion installation and PATH.");

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _isDestroyed) == 1) return;
                    if (svnUI?.CheckoutStatusInfoText != null)
                        SVNLogBridge.UpdateUIField(svnUI.CheckoutStatusInfoText,
                            "<color=#FF4444><b>ERROR: svn client failed to start.</b></color>\n" +
                            $"Details: {ex.Message}", "Checkout");
                });
            }

            return SvnClientAvailable;
        }

        private void ReportSvnClientMissing(string details)
        {
            LogErrorOutputSafe(
                "<color=#FF4444><b>[SVN] svn client NOT FOUND!</b></color>\n" +
                "Ensure Subversion is installed and 'svn' is available on PATH.\n" +
                $"Details: {details}");

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _isDestroyed) == 1) return;
                if (svnUI?.CheckoutStatusInfoText != null)
                    SVNLogBridge.UpdateUIField(svnUI.CheckoutStatusInfoText,
                        "<color=#FF4444><b>ERROR: svn client not found.</b></color>\n" +
                        "Install Subversion and add it to PATH, then restart.", "Checkout");
            });
        }

        public async Task<WorkingCopyDirtyState> GetWorkingCopyDirtyStateAsync(string path, CancellationToken token = default)
        {
            var state = new WorkingCopyDirtyState();
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                state.HasVersionedChanges = true;
                return state;
            }

            try
            {
                string output = await SvnRunner.RunAsync("status", path, token: token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(output)) return state;

                using var reader = new StringReader(output);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    char col0 = line[0];
                    char col1 = line.Length > 1 ? line[1] : ' ';

                    if (col0 == '?') state.UnversionedCount++;
                    else if (col0 != ' ' && col0 != 'I' && col0 != 'X')
                        state.HasVersionedChanges = true;

                    if (col1 != ' ')
                        state.HasVersionedChanges = true;

                    if (col0 == 'C' || col1 == 'C')
                        state.ConflictedCount++;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogErrorOutputSafe($"[SVN] Dirty-state check failed: {ex.Message}");
                state.HasVersionedChanges = true;
            }

            return state;
        }

        public async Task<bool> HasLocalModificationsAsync(string workingDir, bool includeUnversioned,
            CancellationToken token = default)
        {
            var state = await GetWorkingCopyDirtyStateAsync(workingDir, token).ConfigureAwait(false);
            return includeUnversioned ? state.IsDirty : state.IsBlockingDirty;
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

        private void OnDestroy()
        {
            Volatile.Write(ref _isDestroyed, 1);

            if (Instance == this)
                Instance = null;

            SvnRunner.OnProcessingStateChanged -= OnSvnProcessingChanged;

            DisposeFileSystemWatcher();

            ScheduleCancelAndDispose(Interlocked.Exchange(ref _lifetimeCts, null));
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _refreshStatusCts, null));
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _projectSwitchDebounceCts, null));
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _watcherRestartCts, null));
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _saveProjectDebounceCts, null));

            var modulesSnapshot = new List<SVNBase>(_modules.Values);
            _modules.Clear();

            for (int i = 0; i < modulesSnapshot.Count; i++)
            {
                if (modulesSnapshot[i] is IDisposable disposable)
                {
                    try { disposable.Dispose(); } catch { }
                }
            }

            try { _projectLoadGate.Dispose(); } catch { }

            SVNLogBridge.Shutdown();
        }

        /// <summary>
        /// Pobiera CAŁĄ historię z korzenia repozytorium.
        /// limit = 0 oznacza brak limitu.
        /// </summary>
        public async Task<List<SVNRevisionNode>> FetchFullRevisionHistoryAsync(
            int limit = 0,
            CancellationToken cancellationToken = default)
        {
            if (!IsAliveAndActive)
                return new List<SVNRevisionNode>();

            CancellationToken token = cancellationToken == default
                ? (_lifetimeCts?.Token ?? CancellationToken.None)
                : cancellationToken;

            string repoRoot = GetRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot))
                repoRoot = RepositoryUrl;

            if (string.IsNullOrWhiteSpace(repoRoot) && SVNAssetLocator.IsWorkingCopy(WorkingDir))
            {
                try
                {
                    string url = await SvnRunner.GetRepoUrlAsync(WorkingDir, token).ConfigureAwait(false);
                    repoRoot = SVNAssetLocator.GetRepoRoot(url);
                    if (string.IsNullOrWhiteSpace(repoRoot))
                        repoRoot = url;
                }
                catch (OperationCanceledException)
                {
                    return new List<SVNRevisionNode>();
                }
                catch
                {
                    // repoRoot zostaje pusty, obsłużone niżej
                }
            }

            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                LogErrorOutputSafe("[SVN History] RepositoryUrl is empty, cannot fetch history.");
                return new List<SVNRevisionNode>();
            }

            repoRoot = repoRoot.Trim().TrimEnd('/');

            // HEAD:1, nie samo HEAD. Bez --stop-on-copy, bo ucina historię
            // na utworzeniu brancha. --limit tylko, gdy świadomie podany.
            string args = "log --xml -v -r HEAD:1"
                + (limit > 0 ? $" --limit {limit.ToString(CultureInfo.InvariantCulture)}" : string.Empty)
                + $" --non-interactive \"{repoRoot}\"";

            LogOutputSafe($"[SVN History] svn {args}");

            string xml;
            try
            {
                xml = await SvnRunner.RunAsync(
                    args,
                    string.IsNullOrEmpty(WorkingDir) ? Path.GetTempPath() : WorkingDir,
                    false,
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new List<SVNRevisionNode>();
            }
            catch (Exception ex)
            {
                LogErrorOutputSafe($"[SVN History] svn log failed: {ex.Message}");
                return new List<SVNRevisionNode>();
            }

            if (string.IsNullOrWhiteSpace(xml))
            {
                LogErrorOutputSafe("[SVN History] svn log returned empty output.");
                return new List<SVNRevisionNode>();
            }

            int rawCount = 0;
            int searchFrom = 0;
            while ((searchFrom = xml.IndexOf("<logentry", searchFrom, StringComparison.Ordinal)) >= 0)
            {
                rawCount++;
                searchFrom += "<logentry".Length;
            }

            var nodes = ParseSvnLogXml(xml);

            if (nodes.Count > 0)
            {
                LogOutputSafe(
                    $"[SVN History] raw logentry: {rawCount}, parsed: {nodes.Count}, " +
                    $"r{nodes[0].Revision} .. r{nodes[nodes.Count - 1].Revision}, root: {repoRoot}");
            }
            else
            {
                LogErrorOutputSafe(
                    $"[SVN History] raw logentry: {rawCount}, parsed: 0. Root: {repoRoot}");
            }

            return nodes;
        }

        public async Task RefreshRevisionGraphAsync(int limit = 0)
        {
            var nodes = await FetchFullRevisionHistoryAsync(limit).ConfigureAwait(false);
            if (nodes.Count == 0 || !IsAliveAndActive)
                return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                GetModule<SVNRevGraph>()?.RenderGraph(nodes);
            });
        }

        private static List<SVNRevisionNode> ParseSvnLogXml(string xml)
        {
            var result = new List<SVNRevisionNode>();
            if (string.IsNullOrWhiteSpace(xml))
                return result;

            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml);
            }
            catch (Exception ex)
            {
                LogErrorOutputSafe($"[SVN History] Failed to parse svn log XML: {ex.Message}");
                return result;
            }

            var seenRevisions = new HashSet<long>();

            // Descendants, czyli WSZYSTKIE logentry, nie tylko pierwszy.
            foreach (var entry in doc.Descendants("logentry"))
            {
                if (!long.TryParse(entry.Attribute("revision")?.Value,
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out long revision))
                    continue;

                if (!seenRevisions.Add(revision))
                    continue;

                var node = new SVNRevisionNode
                {
                    Revision = revision,
                    Author = entry.Element("author")?.Value?.Trim() ?? string.Empty,
                    Date = entry.Element("date")?.Value?.Trim() ?? string.Empty,
                    Message = entry.Element("msg")?.Value ?? string.Empty,
                    ChangedPaths = new List<string>()
                };

                var pathsElement = entry.Element("paths");
                if (pathsElement != null)
                {
                    foreach (var pathElement in pathsElement.Elements("path"))
                    {
                        string path = pathElement.Value?.Trim();
                        if (string.IsNullOrEmpty(path))
                            continue;

                        string action = pathElement.Attribute("action")?.Value;
                        if (string.IsNullOrEmpty(action))
                            action = "M";

                        // Format "A /trunk/plik", taki jakiego oczekują
                        // SVNGraphItem i SVNGraphRenderer.
                        node.ChangedPaths.Add(action + " " + path);

                        string copyFromPath = pathElement.Attribute("copyfrom-path")?.Value;
                        if (!string.IsNullOrEmpty(copyFromPath) &&
                            string.IsNullOrEmpty(node.CopyFromPath) &&
                            IsBranchOrTagRoot(path))
                        {
                            node.CopyFromPath = copyFromPath;
                            if (long.TryParse(pathElement.Attribute("copyfrom-rev")?.Value,
                                    NumberStyles.Integer, CultureInfo.InvariantCulture, out long copyRev))
                                node.CopyFromRev = copyRev;
                        }

                        bool propMods = string.Equals(
                            pathElement.Attribute("prop-mods")?.Value, "true",
                            StringComparison.OrdinalIgnoreCase);

                        if (propMods && (path == "/" || path == "/trunk" ||
                                         path.EndsWith("/trunk", StringComparison.Ordinal) ||
                                         IsBranchOrTagRoot(path)))
                        {
                            node.HasMergeInfoChange = true;
                        }
                    }
                }

                result.Add(node);
            }

            // svn log -r HEAD:1 oddaje malejąco, a AnalyzeBranches potrzebuje
            // kolejności chronologicznej. RenderGraph sortuje sobie malejąco.
            result.Sort((a, b) => a.Revision.CompareTo(b.Revision));
            return result;
        }

        private static bool IsBranchOrTagRoot(string path)
        {
            // /branches/feature albo /projekt/branches/feature
            var segments = path.Trim('/').Split('/');
            if (segments.Length < 2)
                return false;

            string parent = segments[segments.Length - 2];
            return parent == "branches" || parent == "tags";
        }

        // Anuluje pracę poprzedniego projektu przy przełączeniu.
        // Nie blokuje, nie czeka na gate ani na operacje svn
        // i nie rusza _lifetimeCts.
        public void CancelProjectScopedWorkForSwitch()
        {
            if (Volatile.Read(ref _isDestroyed) == 1)
                return;

            // Podmiana atomowa: nowe operacje dostaną świeże CTS,
            // a stare anulujemy w tle, bo Cancel() odpala
            // callbacki synchronicznie na wywołującym wątku.
            var oldRefresh = Interlocked.Exchange(ref _refreshStatusCts, null);
            var oldSwitch = Interlocked.Exchange(ref _projectSwitchDebounceCts, null);
            var oldWatcher = Interlocked.Exchange(ref _watcherRestartCts, null);
            var oldSave = Interlocked.Exchange(ref _saveProjectDebounceCts, null);

            try { GetModule<SVNStatus>()?.CancelCurrentRefresh(); } catch { }

            Interlocked.Exchange(ref _diskChangesDetectedFlag, 0);
            Interlocked.Exchange(ref _isUpdatingSize, 0);

            _ = Task.Run(() =>
            {
                if (oldRefresh != null) ScheduleCancelAndDispose(oldRefresh);
                if (oldSwitch != null) ScheduleCancelAndDispose(oldSwitch);
                if (oldWatcher != null) ScheduleCancelAndDispose(oldWatcher);
                if (oldSave != null) ScheduleCancelAndDispose(oldSave);
            });
        }

#if UNITY_EDITOR
        [InitializeOnLoad]
        public static class SvnEditorLifecycle
        {
            static SvnEditorLifecycle()
            {
                EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
                EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            }

            private static void OnPlayModeStateChanged(PlayModeStateChange state)
            {
                if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredPlayMode)
                {
                    SvnProcessTracker.KillAll();
                    SvnRunner.ResetStaticState();
                    _managerLock.ResetForEditorReload();
                    if (state == PlayModeStateChange.ExitingPlayMode)
                        Instance = null;
                }
            }
        }
#endif
    }
}