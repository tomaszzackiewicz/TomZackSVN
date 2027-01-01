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

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                try { OnRepositoryStateChanged?.Invoke(); }
                catch (Exception ex) { LogErrorSafe($"[SVNManager] OnRepositoryStateChanged handler: {ex.Message}"); }
            });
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

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (Volatile.Read(ref _isDestroyed) == 1 || this == null) return;
                    OnProcessingStateChanged?.Invoke(_isProcessing);
                });
            }
        }

        private void Awake()
        {
            Application.runInBackground = true;

            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            Volatile.Write(ref _isDestroyed, 0);

            _lifetimeCts = new CancellationTokenSource();

            SVNLogger.Initialize();

            if (svnUI == null)
            {
                LogErrorOutputSafe("[SVN] CRITICAL: svnUI reference is not assigned in SVNManager Inspector!");
                return;
            }

            svnUI.SvnManager = this;

            InitializeAllModules();

            SvnRunner.OnProcessingStateChanged -= OnSvnProcessingChanged;
            SvnRunner.OnProcessingStateChanged += OnSvnProcessingChanged;

            _cachedPoller = GetComponent<SVNPollingService>();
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
            _modules.Clear();

            try
            {
                RegisterModule(new SVNAdd(svnUI, this));
                RegisterModule(new SVNBranchTag(svnUI, this));
                RegisterModule(new SVNCheckout(svnUI, this));
                RegisterModule(new SVNClean(svnUI, this));
                RegisterModule(new SVNCommit(svnUI, this));
                RegisterModule(new SVNExternal(svnUI, this));
                RegisterModule(new SVNLoad(svnUI, this));
                RegisterModule(new SVNLock(svnUI, this));
                RegisterModule(new SVNLog(svnUI, this));
                RegisterModule(new SVNMerge(svnUI, this));
                RegisterModule(new SVNMissing(svnUI, this));
                RegisterModule(new SVNResolve(svnUI, this));
                RegisterModule(new SVNRevert(svnUI, this));
                RegisterModule(new SVNSettings(svnUI, this));
                RegisterModule(new SVNShelve(svnUI, this));
                RegisterModule(new SVNStatus(svnUI, this));
                RegisterModule(new SVNTerminal(svnUI, this));
                RegisterModule(new SVNUpdate(svnUI, this));
                RegisterModule(new SVNDiff(svnUI, this));
                RegisterModule(new SVNBlame(svnUI, this));
                RegisterModule(new SVNRevGraph(svnUI, this));
                RegisterModule(new SVNBar(svnUI, this));
                RegisterModule(new SVNIgnore(svnUI, this));
                RegisterModule(new SVNRepoBrowser(svnUI, this));
                RegisterModule(new SVNRevision(svnUI, this));
                RegisterModule(new SVNRepoRepair(svnUI, this));
                RegisterModule(new SVNSnapshot(svnUI, this));
                RegisterModule(new SVNFileProtection(svnUI, this));
                RegisterModule(new SVNAutoLock(svnUI, this));
                RegisterModule(new SVNProperties(svnUI, this));
                RegisterModule(new SVNInfo(svnUI, this));

                LogOutputSafe($"<color=green>[SVN] Successfully initialized {_modules.Count} modules manually.</color>");
            }
            catch (Exception e)
            {
                LogErrorOutputSafe($"[SVN] Manual initialization failed: {e.Message}");
            }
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

            _ = StartAsync().ContinueWith(t =>
            {
                if (t.IsFaulted && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogException(t.Exception);
            }, TaskScheduler.Default);
        }

        private async Task StartAsync()
        {
            if (!IsAliveAndActive || svnUI == null) return;

            SetupInputListeners();

            string lastPath = PlayerPrefs.GetString("SVN_LastOpenedProjectPath", string.Empty);
            var projects = ProjectSettings.LoadProjects();

            var lastProject = projects.Find(p =>
                !string.IsNullOrEmpty(p.workingDir) &&
                string.Equals(
                    p.workingDir.Replace("\\", "/").TrimEnd('/'),
                    lastPath.Replace("\\", "/").TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase));

            string pausedCheckoutPath = PlayerPrefs.GetString("SVN_CheckoutPaused_Path", string.Empty);
            if (!string.IsNullOrEmpty(pausedCheckoutPath) &&
                Directory.Exists(Path.Combine(pausedCheckoutPath, ".svn")))
            {
                LogOutputSafe(
                    $"<color=yellow>[SVN] Detected paused checkout: {pausedCheckoutPath}. " +
                    "Complete it in the Checkout → Resume panel.</color>");
            }

            bool svnOk = await VerifySvnClientInstalledAsync().ConfigureAwait(false);
            if (!IsAliveAndActive) return;

            if (svnOk && !string.IsNullOrEmpty(lastPath))
            {
                bool workingCopyAlive =
                    lastProject != null &&
                    !string.IsNullOrWhiteSpace(lastProject.workingDir) &&
                    Directory.Exists(lastProject.workingDir) &&
                    SVNAssetLocator.IsWorkingCopy(lastProject.workingDir);

                if (workingCopyAlive && await LoadProject(lastProject).ConfigureAwait(false))
                {
                    OnProjectChanged?.Invoke(lastProject);

                    if (projectSelectionPanel != null)
                        projectSelectionPanel.gameObject.SetActive(false);
                }
                else
                {
                    GetModule<SVNBar>()?.ShowNoWorkingCopy(lastProject?.projectName);
                    LogOutputSafe(
                        $"<color=#8B0000>>[SVN] Working copy '{lastProject?.projectName ?? lastPath}' is missing on disk. Showing project selection.</color>");

                    if (projectSelectionPanel != null)
                    {
                        projectSelectionPanel.gameObject.SetActive(true);
                        projectSelectionPanel.RefreshList();
                    }
                }
            }
            else
            {
                projectSelectionPanel?.gameObject.SetActive(true);
                projectSelectionPanel?.RefreshList();
                CurrentProject = null;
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

            static void SyncField(TMP_InputField field, string value)
            {
                if (field != null) field.SetTextWithoutNotify(value ?? string.Empty);
            }

            if (source != SettingsSource.Settings)
            {
                SyncField(svnUI.SettingsRepoUrlInput, RepositoryUrl);
                SyncField(svnUI.SettingsWorkingDirInput, WorkingDir);
                SyncField(svnUI.SettingsSshKeyPathInput, CurrentKey);
            }

            if (source != SettingsSource.Checkout)
            {
                SyncField(svnUI.CheckoutRepoUrlInput, RepositoryUrl);
                SyncField(svnUI.CheckoutDestFolderInput, WorkingDir);
                SyncField(svnUI.CheckoutPrivateKeyInput, CurrentKey);
            }

            if (source != SettingsSource.Load)
            {
                SyncField(svnUI.LoadRepoUrlInput, RepositoryUrl);
                SyncField(svnUI.LoadDestFolderInput, WorkingDir);
                SyncField(svnUI.LoadPrivateKeyInput, CurrentKey);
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
            currentUserName = "Detecting...";
            if (string.IsNullOrEmpty(WorkingDir)) return currentUserName = "Unknown";

            if (!SVNAssetLocator.IsWorkingCopy(WorkingDir))
                return currentUserName = Environment.UserName.ToLowerInvariant();

            try
            {
                CancellationToken token = _lifetimeCts?.Token ?? CancellationToken.None;
                string xmlOutput = await SvnRunner.RunAsync("info --xml", WorkingDir, false, token).ConfigureAwait(false);
                string detected = SVNAssetLocator.ExtractUserFromUrl(xmlOutput);
                if (!string.IsNullOrEmpty(detected)) return currentUserName = detected;

                string authOutput = await SvnRunner.RunAsync("auth", WorkingDir, false, token).ConfigureAwait(false);
                using var reader = new StringReader(authOutput ?? string.Empty);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("Username:", StringComparison.Ordinal))
                        return currentUserName = trimmed.Substring("Username:".Length).Trim();
                }
            }
            catch { }

            return currentUserName = Environment.UserName.ToLowerInvariant();
        }

        public Task<bool> LoadProject(SVNProject project)
        {
            if (project == null || !IsAliveAndActive) return Task.FromResult(false);

            if (UnityMainThreadDispatcher.IsMainThread)
                return LoadProjectCore(project);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            UnityMainThreadDispatcher.Enqueue(async () =>
            {
                try { tcs.TrySetResult(await LoadProjectCore(project).ConfigureAwait(true)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return tcs.Task;
        }

        public async Task<bool> LoadProjectCore(SVNProject project)
        {
            if (project == null || !IsAliveAndActive) return false;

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
                await _projectLoadGate.WaitAsync(lifetimeToken).ConfigureAwait(false);
                gateEntered = true;

                if (!IsAliveAndActive || IsUpdateRunning) return false;

                if (string.IsNullOrWhiteSpace(project.workingDir) ||
                    !Directory.Exists(project.workingDir) ||
                    !SVNAssetLocator.IsWorkingCopy(project.workingDir))
                {
                    LogErrorOutputSafe(
                        $"[SVN] Cannot load project '{project.projectName ?? "?"}': working copy missing at '{project.workingDir}'. Restore it with Checkout.");

                    GetModule<SVNBar>()?.ShowNoWorkingCopy(project.projectName);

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

                await _managerLock.EnterWriteAsync(lifetimeToken).ConfigureAwait(false);
                try
                {
                    CurrentProject = project;
                    WorkingDir = CleanPath(SVNAssetLocator.NormalizePath(project.workingDir));

                    string newRepoUrl = project.repoUrl ?? string.Empty;
                    if (!string.Equals(
                            (RepositoryUrl ?? string.Empty).TrimEnd('/'),
                            newRepoUrl.TrimEnd('/'),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        RepositoryUrl = newRepoUrl;
                        GetModule<SVNRepoBrowser>()?.InvalidatePathCache();
                    }
                    else
                    {
                        RepositoryUrl = newRepoUrl;
                    }

                    CurrentKey = SVNAssetLocator.NormalizePath(project.privateKeyPath);

                    if (string.IsNullOrWhiteSpace(CurrentKey))
                        CurrentKey = SvnRunner.KeyPath;

                    MergeToolPath = GetSettingWithFallback(project.mergeToolPath, KEY_TEXTEDITOR_TOOL);
                    DiffToolPath = GetSettingWithFallback(project.diffToolPath, KEY_DIFF_TOOL);
                    ResolveToolPath = GetSettingWithFallback(project.resolveToolPath, KEY_RESOLVE_TOOL);
                    BlameToolPath = GetSettingWithFallback(project.blameToolPath, KEY_BLAME_TOOL);
                    SvnRunner.KeyPath = CurrentKey;
                    SshOptions = GetSettingWithFallback(project.sshOptions, KEY_SSH_OPTIONS)
                                 ?? "-o ServerAliveInterval=15 -o ServerAliveCountMax=10 -o IPQoS=throughput";
                    SvnRunner.SshOptions = SshOptions;

                    ProjectSettings.UpdateProject(project.workingDir, p => p.lastOpened = DateTime.UtcNow);
                }
                finally
                {
                    _managerLock.ExitWrite();
                }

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

                var barModule = GetModule<SVNBar>();
                barModule?.SetLoadingContent(project.projectName ?? "Project");

                string keySnapshot = CurrentKey;
                string workingDirSnapshot = WorkingDir;
                string repoUrlSnapshot = RepositoryUrl;
                bool snapshotApplying = _isApplyingSnapshot;

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;

                    _isApplyingSnapshot = true;
                    try
                    {
                        SynchronizeConnectionSettings(SettingsSource.None,
                            url: repoUrlSnapshot,
                            workingDirValue: workingDirSnapshot,
                            key: keySnapshot);
                    }
                    finally
                    {
                        _isApplyingSnapshot = snapshotApplying;
                    }

                    SVNPrefs.SetString("SVN_LastOpenedProjectPath", WorkingDir);
                    SVNPrefs.SetString("SVN_LastOpenedProjectId", project.projectId);

                    var statusModule = GetModule<SVNStatus>();
                    statusModule?.ClearCurrentData();
                });

                if (Directory.Exists(WorkingDir))
                {
                    await InitializeActiveProject(project).ConfigureAwait(false);
                }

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

        private async Task InitializeActiveProject(SVNProject project)
        {
            if (string.IsNullOrEmpty(CurrentUserName) || CurrentUserName == "Unknown")
                await AutoDetectSvnUser().ConfigureAwait(false);

            if (!IsAliveAndActive) return;

            var barModule = GetModule<SVNBar>();
            if (barModule != null)
            {
                await barModule.ShowProjectInfo(project, WorkingDir).ConfigureAwait(false);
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

            await RefreshRepositoryInfo().ConfigureAwait(false);
            if (!IsAliveAndActive) return;

            await TryAutoSwitchToTrunkAsync().ConfigureAwait(false);
            if (!IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive || svnUI?.TreeDisplay == null) return;
                SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "<i>Loading changes...</i>", "TREE", append: false);
            });

            try
            {
                await RefreshStatus(force: true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogErrorOutputSafe($"[SVN Init] Initial status refresh failed: {ex.Message}");
            }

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
                            $"<color={SVNColors.Warning}>[SVN Init] Changes tree still empty after load — retrying status refresh.</color>");
                        await RefreshStatus(force: true).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    LogErrorOutputSafe($"[SVN Init] Safety-net refresh failed: {ex.Message}");
                }
            }, lifetimeToken);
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
                OnProjectChanged?.Invoke(project);
            });
        }

        public void RaiseProjectChanged(SVNProject project)
        {
            if (!IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                OnProjectChanged?.Invoke(project);
            });
        }

        public void RaiseSnapshotChanged(SVNProjectInfoSnapshot snapshot)
        {
            if (!IsAliveAndActive) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!IsAliveAndActive) return;
                OnSnapshotChanged?.Invoke(snapshot);
            });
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

        public async Task RefreshStatus(bool force = false)
        {
            if (!IsAliveAndActive || string.IsNullOrEmpty(WorkingDir)) return;

            if (!Directory.Exists(WorkingDir) || !SVNAssetLocator.IsWorkingCopy(WorkingDir))
            {
                LogOutputSafe($"<color={SVNColors.Error}>[SVN] Working copy is missing — status refresh skipped.</color>");
                GetModule<SVNBar>()?.ShowNoWorkingCopy(CurrentProject?.projectName);
                return;
            }

            if (IsProcessing && !force) return;
            if (IsUpdateRunning) return;

            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _refreshStatusCts, newCts);
            ScheduleCancelAndDispose(oldCts);

            CancellationToken token = newCts.Token;

            try
            {
                GetModule<SVNStatus>()?.CancelCurrentRefresh();

                var statusModule = GetModule<SVNStatus>();
                if (statusModule == null) return;

                await statusModule.ExecuteRefreshWithAutoExpand(force: force).ConfigureAwait(false);
                if (!IsAliveAndActive || token.IsCancellationRequested) return;

                await PostProcessStatus().ConfigureAwait(false);
                if (!IsAliveAndActive || token.IsCancellationRequested) return;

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

            var statusModule = GetModule<SVNStatus>();
            if (statusModule == null)
                return;

            try
            {
                await Task.Yield();

                string root = WorkingDir;
                if (string.IsNullOrEmpty(root) || !IsAliveAndActive)
                    return;

                var lockDict = await statusModule.GetLocksDictionaryAsync(root).ConfigureAwait(false);
                if (lockDict == null || lockDict.Count == 0 || !IsAliveAndActive)
                    return;

                statusModule.ApplyLockColors(statusModule.GetCurrentData(), lockDict);

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    statusModule.RefreshVisibleUIOnly();
                });
            }
            catch (Exception e)
            {
                LogErrorOutputSafe($"[SVN] RefreshLocksSafe failed: {e.Message}");
            }
        }

        private async Task PostProcessStatus()
        {
            if (!IsAliveAndActive) return;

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
                LogErrorOutputSafe("[SVN] Conflicts detected! Opening Resolve panel.");

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!IsAliveAndActive) return;
                    panelHandler?.Button_OpenResolve();
                });

                var resolveModule = GetModule<SVNResolve>();
                if (resolveModule != null)
                    await resolveModule.RefreshConflictUI().ConfigureAwait(false);
            }

            await UpdateStatus().ConfigureAwait(false);
            await RefreshLocksSafe().ConfigureAwait(false);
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

            svnUI.SettingsRepoUrlInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Settings, url: v);
            });

            svnUI.SettingsSshKeyPathInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Settings, key: v);
            });

            svnUI.SettingsWorkingDirInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Settings, workingDirValue: v);
            });

            svnUI.CheckoutRepoUrlInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Checkout, url: v);
            });

            svnUI.CheckoutDestFolderInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Checkout, workingDirValue: v);
            });

            svnUI.CheckoutPrivateKeyInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Checkout, key: v);
            });

            svnUI.LoadRepoUrlInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Load, url: v);
            });

            svnUI.LoadDestFolderInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Load, workingDirValue: v);
            });

            svnUI.LoadPrivateKeyInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                SynchronizeConnectionSettings(SettingsSource.Load, key: v);
            });

            svnUI.SettingsMergeToolPathInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                MergeToolPath = v.Trim();
                DebounceSaveProject();
            });

            svnUI.SettingsResolveToolPathInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                ResolveToolPath = v.Trim();
                DebounceSaveProject();
            });

            svnUI.SettingsDiffToolPathInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                DiffToolPath = v.Trim();
                DebounceSaveProject();
            });

            svnUI.SettingsBlameToolPathInput?.onValueChanged.AddListener(v =>
            {
                if (_ignoreSync || _isApplyingSnapshot) return;
                BlameToolPath = v.Trim();
                DebounceSaveProject();
            });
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