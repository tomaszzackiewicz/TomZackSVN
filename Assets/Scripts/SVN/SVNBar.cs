using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using System.Security.Cryptography;
using System.Text;

namespace SVN.Core
{
    public enum BarState
    {
        Idle,
        Updating,
        PostUpdate
    }

    public class SVNBar : SVNBase, IDisposable
    {
        private static volatile string _cachedAppVersion;
        private static volatile bool _appVersionCaptureAttempted;
        private static volatile string _persistentDataPath;

        // FIX: wersja svn jest stala miedzy uruchomieniami, wiec trzymamy
        // ja w PlayerPrefs. Snapshot nigdy nie czeka na proces
        // svn --version, a odswiezenie w tle idzie dopiero, gdy
        // SvnRunner nie ma aktywnych operacji. Wczesniej await na
        // versionTask po getInfo dokladal do bara do 81 ms, bo proces
        // wersji konczyl sie ostatni sposrod rownoleglych procesow svn.
        private const string SvnVersionPrefsKey = "SVNBar.SvnVersion";
        private const int SvnVersionRefreshMaxIdleWaitMs = 15000;
        private static volatile string _persistedSvnVersion;
        private static volatile bool _persistedSvnVersionCaptureAttempted;
        private const string SvnVersionPrefsTimeKey = "SVNBar.SvnVersionUnixSeconds";
        private const long SvnVersionRefreshIntervalSeconds = 7L * 24L * 60L * 60L;

        private const int MonitorIntervalMs = 20000;
        private const int MonitorBusyDelayMs = 3000;
        private const int MonitorInitialDelayMs = 1200;

        // FIX: rozmiar to wartosc przyblizona (~), nie ma powodu skanowac
        // calego WC co 10 sekund ani przy kazdym otwarciu projektu.
        private const int SizeCacheTtlSeconds = 300;
        private const int HeavyCacheTtlSeconds = 60;

        private volatile string _svnVersionCached = "";
        private static long _persistedSvnVersionUnixSeconds;

        private Task _svnVersionTask;
        private readonly object _svnVersionLock = new object();

        private const int HeavyCacheV2TtlSeconds = 60;

        private readonly object _heavyCacheV2Lock = new object();

        private readonly Dictionary<string, (DateTime time, string remoteRevision, bool isOutdated, bool checkoutIncomplete)> _heavyCacheV2 =
            new Dictionary<string, (DateTime time, string remoteRevision, bool isOutdated, bool checkoutIncomplete)>(
                StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, (DateTime time, string infoPath)>
    _infoPathCache = new();
        private readonly object _infoPathCacheLock = new object();

        private readonly Dictionary<string, (DateTime time, string working, string total)>
            _sizeCache = new();

        private static readonly System.Diagnostics.Stopwatch BarClock =
    System.Diagnostics.Stopwatch.StartNew();

        private readonly object _sizeCacheLock = new object();
        private readonly object _snapshotLock = new object();

        private long _lastSizeCacheCleanupTick;

        private (string path, string root) _wcRootCache;
        private readonly object _wcRootCacheLock = new object();

        private volatile bool _checkoutIncomplete;

        private CancellationTokenSource _snapshotCts;

        private volatile BarState _state = BarState.Idle;

        private volatile string _desiredContent = "";
        private string _lastRenderedContent = string.Empty;

        private readonly object _renderLock = new object();

        private readonly SemaphoreSlim _refreshGate = new SemaphoreSlim(1, 1);
        private DateTime _lastRemoteHeadCheckUtc = DateTime.MinValue;
        private const double SingleFileHeadCooldownSeconds = 5.0;

        private CancellationTokenSource _monitorCts;

        private int _monitorScanFlag;

        private volatile bool _disposed;
        private int _tickCount;
        private bool _prewarmDone;

        // FIX: ciezkie sprawdzenia (HEAD, status -u, status, skan rozmiaru)
        // maja cache i flage wymuszenia. Bez tego kazde ShowProjectInfo
        // odpalalo komplet skanow od nowa.
        private readonly Dictionary<string, (DateTime time, string remoteRevision, bool outdated, bool? incomplete)>
            _heavyCache = new();
        private readonly object _heavyCacheLock = new object();
        private volatile bool _sizeScanForced;
        private volatile bool _heavyScanForced;

        public BarState CurrentState => _state;

        public SVNBar(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            CaptureAppVersionOnMainThread();
            CapturePersistedSvnVersionOnMainThread();

            if (!string.IsNullOrWhiteSpace(_persistedSvnVersion))
                _svnVersionCached = _persistedSvnVersion;
        }

        private static void CaptureAppVersionOnMainThread()
        {
            if (string.IsNullOrWhiteSpace(_persistentDataPath))
            {
                try
                {
                    _persistentDataPath = Application.persistentDataPath;
                }
                catch
                {
                }
            }

            if (_appVersionCaptureAttempted)
                return;

            _appVersionCaptureAttempted = true;

            try
            {
                _cachedAppVersion = Application.version;
            }
            catch
            {
                _cachedAppVersion = string.Empty;
            }
        }

        private static void CapturePersistedSvnVersionOnMainThread()
        {
            if (_persistedSvnVersionCaptureAttempted)
                return;

            _persistedSvnVersionCaptureAttempted = true;

            try
            {
                string version = PlayerPrefs.GetString(SvnVersionPrefsKey, string.Empty);
                _persistedSvnVersion = string.IsNullOrWhiteSpace(version)
                    ? string.Empty
                    : version.Trim();

                string stamp = PlayerPrefs.GetString(SvnVersionPrefsTimeKey, string.Empty);
                long parsed = long.TryParse(stamp, out long value) ? value : 0;
                Interlocked.Exchange(ref _persistedSvnVersionUnixSeconds, parsed);
            }
            catch
            {
                _persistedSvnVersion = string.Empty;
                Interlocked.Exchange(ref _persistedSvnVersionUnixSeconds, 0);
            }
        }

        // FIX: etapy prewarmu. 0 to loading jak dotychczas, 1 to tresc
        // Updating, 2 to Normal w wariancie outdated, 3 to Normal
        // w wariancie incomplete. Kazdy etap w osobnej klatce, koszt
        // widac w logu per etap. Tresc widoczna jest przywracana
        // w tej samej klatce, wiec nie ma migotania.
        private void PrewarmStatusText(int stage)
        {
            try
            {
                if (_state != BarState.Idle)
                    return;

                var text = svnUI?.StatusInfoText;
                if (text == null)
                    return;

                if (stage == 0)
                {
                    string current = text.text ?? string.Empty;
                    string desired;
                    lock (_renderLock)
                    {
                        desired = _desiredContent;
                    }

                    if (!string.IsNullOrEmpty(desired) &&
                        !string.Equals(desired, current, StringComparison.Ordinal))
                    {
                        return;
                    }

                    var watch = System.Diagnostics.Stopwatch.StartNew();

                    SetLoadingContent("Project");

                    string warm;
                    lock (_renderLock)
                    {
                        warm = _desiredContent;
                    }

                    text.text = warm;
                    text.ForceMeshUpdate();

                    lock (_renderLock)
                    {
                        _lastRenderedContent = warm;
                    }

                    watch.Stop();
                    LogWarningSafe($"[PERF] SVNBar prewarm loading {watch.ElapsedMilliseconds} ms");
                    return;
                }

                if (stage == 1)
                {
                    var snapshot = GetCurrentSnapshotSafe();

                    string projectName =
                        KnownBarValue(snapshot?.ProjectName) ??
                        KnownBarValue(svnManager?.CurrentProject?.projectName) ??
                        "Project";

                    string workingSize = HasValidSizes(snapshot)
                        ? snapshot.WorkingCopySize
                        : "123.45 MB";

                    string totalSize = HasValidSizes(snapshot)
                        ? snapshot.RepoTotalSize
                        : "678.90 GB";

                    PrewarmBarContent(
                        BuildUpdatingContent(projectName, workingSize, totalSize),
                        "updating");

                    // JIT sciezki BeginUpdate bez skutkow ubocznych:
                    // monitor z pustym katalogiem nic nie skanuje,
                    // a RunSizeMonitor z anulowanym tokenem konczy sie
                    // na pierwszym await.
                    try
                    {
                        StartSizeMonitor(string.Empty);
                        StopSizeMonitor();

                        using (var cts = new CancellationTokenSource())
                        {
                            cts.Cancel();
                            _ = RunSizeMonitor("C:/Project", cts.Token);
                        }
                    }
                    catch
                    {
                    }

                    return;
                }

                if (stage == 2)
                {
                    PrewarmBarContent(
                        BuildNormalContent(
                            BuildPrewarmSnapshot(outdated: true, incomplete: false),
                            false),
                        "normal-outdated");
                    return;
                }

                if (stage == 3)
                {
                    PrewarmBarContent(
                        BuildNormalContent(
                            BuildPrewarmSnapshot(outdated: false, incomplete: true),
                            false),
                        "normal-incomplete");
                }
            }
            catch
            {
                // Prewarm is best effort only.
            }
        }

        private void PrewarmBarContent(string warmContent, string label)
        {
            if (string.IsNullOrEmpty(warmContent))
                return;

            var text = svnUI?.StatusInfoText;
            if (text == null)
                return;

            string originalText = text.text ?? string.Empty;

            var watch = System.Diagnostics.Stopwatch.StartNew();

            text.text = warmContent;
            text.ForceMeshUpdate();

            string restore;
            lock (_renderLock)
            {
                restore = _desiredContent;
            }

            if (string.IsNullOrEmpty(restore))
                restore = originalText;

            if (!string.Equals(restore, warmContent, StringComparison.Ordinal))
            {
                text.text = restore;
                text.ForceMeshUpdate();
            }

            lock (_renderLock)
            {
                _lastRenderedContent = restore;
            }

            watch.Stop();
            LogWarningSafe($"[PERF] SVNBar prewarm {label} {watch.ElapsedMilliseconds} ms");
        }

        private SVNProjectInfoSnapshot BuildPrewarmSnapshot(bool outdated, bool incomplete)
        {
            var current = GetCurrentSnapshotSafe();

            long revision = long.TryParse(current?.Revision?.Trim(), out long parsed)
                ? parsed
                : 323;

            return new SVNProjectInfoSnapshot
            {
                ProjectName =
                    KnownBarValue(current?.ProjectName) ??
                    KnownBarValue(svnManager?.CurrentProject?.projectName) ??
                    "Project",
                WorkingDir =
                    KnownBarValue(current?.WorkingDir) ??
                    KnownBarValue(svnManager?.WorkingDir) ??
                    "C:/Project",
                Revision = revision.ToString(),
                Author = KnownBarValue(current?.Author) ?? "author",
                Date =
                    KnownBarValue(current?.Date) ??
                    "2027-01-02 12:34:56 +0100 (Sat, 02 Jan 2027)",
                Branch = KnownBarValue(current?.Branch) ?? "trunk",
                Server = KnownBarValue(current?.Server) ?? "127.0.0.1",
                RelativeUrl = KnownBarValue(current?.RelativeUrl) ?? "^/trunk",
                Url = KnownBarValue(current?.Url) ?? "svn+ssh://127.0.0.1/repo/trunk",
                RepoRoot = KnownBarValue(current?.RepoRoot) ?? "svn+ssh://127.0.0.1/repo",
                WorkingCopySize = HasValidSizes(current)
                    ? current.WorkingCopySize
                    : "123.45 MB",
                RepoTotalSize = HasValidSizes(current)
                    ? current.RepoTotalSize
                    : "678.90 GB",
                CurrentUser =
                    KnownBarValue(current?.CurrentUser) ??
                    KnownBarValue(svnManager?.CurrentUserName) ??
                    "user",
                AppVersion =
                    KnownBarValue(current?.AppVersion) ??
                    KnownBarValue(_cachedAppVersion) ??
                    "1.0.0",
                SvnVersion =
                    KnownBarValue(current?.SvnVersion) ??
                    KnownBarValue(_svnVersionCached) ??
                    "1.14.5",
                RemoteRevision = (revision + 1).ToString(),
                IsOutdated = outdated,
                CheckoutIncomplete = incomplete,
                UpdateInterrupted = false,
                UpdateInterruptedReason = null,
                IsValid = true
            };
        }

        private bool IsInactive() => _disposed || SVNLogBridge.IsShuttingDown;

        private CancellationTokenSource ReplaceSnapshotCts()
        {
            var newCts = new CancellationTokenSource();

            var oldCts = Interlocked.Exchange(
                ref _snapshotCts,
                newCts);

            CancelLaterOffMainThread(oldCts, "snapshot");

            return newCts;
        }

        private void CancelSnapshotWork()
        {
            var oldCts = Interlocked.Exchange(
                ref _snapshotCts,
                null);

            CancelLaterOffMainThread(oldCts, "snapshot");
        }

        // FIX: Cancel() wykonuje callbacki zarejestrowane na tokenie
        // synchronicznie na watku wywolujacym. Token snapshotu trafia
        // do SvnRunner (getInfo, HEAD, status w FillHeavy), wiec
        // anulowanie z BeginUpdate placilo na glownym watku za
        // zabijanie procesow svn (cancel=113 ms przy kliknieciu
        // Update w trakcie lock-fetch). Exchange powyzej juz
        // uniewaznia stare zadanie (IsCurrentSnapshotRequest),
        // wiec samo Cancel moze pojsc na threadpool. Przy zamykaniu
        // aplikacji anulujemy synchronicznie, zeby zdazyc przed
        // wyjsciem z procesu.
        private static void CancelLaterOffMainThread(
            CancellationTokenSource cts,
            string label)
        {
            if (cts == null)
                return;

            if (SVNLogBridge.IsShuttingDown)
            {
                SVNShared.CancelAndDisposeLater(cts);
                return;
            }

            _ = Task.Run(() =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();

                try
                {
                    SVNShared.CancelAndDisposeLater(cts);
                }
                catch
                {
                }

                watch.Stop();

                if (watch.ElapsedMilliseconds >= 16)
                {
                    LogWarningSafe(
                        $"[PERF] SVNBar cancel-bg {label}={watch.ElapsedMilliseconds} ms");
                }
            });
        }

        private bool IsCurrentSnapshotRequest(CancellationTokenSource cts)
        {
            return cts != null &&
                   ReferenceEquals(
                       Interlocked.CompareExchange(
                           ref _snapshotCts,
                           null,
                           null),
                       cts);
        }

        private void SetCurrentSnapshotSafe(SVNProjectInfoSnapshot snapshot)
        {
            var manager = svnManager;
            if (manager == null || IsInactive())
                return;

            lock (_snapshotLock)
            {
                // Snapshot mogl powstac, zanim odswiezenie wersji w tle
                // sie skonczylo. Uzupelniamy z cache przy ustawianiu.
                if (snapshot != null &&
                    (string.IsNullOrWhiteSpace(snapshot.SvnVersion) ||
                     snapshot.SvnVersion == "...") &&
                    !string.IsNullOrWhiteSpace(_svnVersionCached))
                {
                    snapshot.SvnVersion = _svnVersionCached;
                }

                manager.CurrentSnapshot = snapshot;
            }
        }

        private SVNProjectInfoSnapshot GetCurrentSnapshotSafe()
        {
            var manager = svnManager;
            if (manager == null)
                return null;

            lock (_snapshotLock)
            {
                return manager.CurrentSnapshot;
            }
        }

        private void EnsureSnapshotMetadataSafe(string projectName, string workingDir, bool replaceIfDifferent)
        {
            var manager = svnManager;
            if (manager == null || IsInactive())
                return;

            lock (_snapshotLock)
            {
                var current = manager.CurrentSnapshot;
                bool replaceSnapshot = replaceIfDifferent && (
                    current == null ||
                    !string.Equals(current.ProjectName, projectName, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(current.WorkingDir) &&
                     !string.IsNullOrWhiteSpace(workingDir) &&
                     !string.Equals(
                         NormalizeCacheKey(current.WorkingDir),
                         NormalizeCacheKey(workingDir),
                         StringComparison.OrdinalIgnoreCase)));

                if (replaceSnapshot)
                {
                    current = new SVNProjectInfoSnapshot
                    {
                        ProjectName = projectName,
                        WorkingDir = workingDir,
                        WorkingCopySize = "...",
                        RepoTotalSize = "...",
                        IsValid = true
                    };
                    manager.CurrentSnapshot = current;
                    return;
                }

                if (current != null)
                {
                    if (string.IsNullOrWhiteSpace(current.ProjectName))
                        current.ProjectName = projectName;

                    if (string.IsNullOrWhiteSpace(current.WorkingDir))
                        current.WorkingDir = workingDir;
                }
            }
        }

        private bool IsSameCurrentSnapshot(SVNProjectInfoSnapshot snapshot)
        {
            if (snapshot == null)
                return false;

            return ReferenceEquals(GetCurrentSnapshotSafe(), snapshot);
        }

        private static bool HasValidSizes(SVNProjectInfoSnapshot snapshot)
        {
            return snapshot != null &&
                   !string.IsNullOrWhiteSpace(snapshot.WorkingCopySize) &&
                   snapshot.WorkingCopySize != "..." &&
                   !string.Equals(snapshot.WorkingCopySize, "Size unknown", StringComparison.OrdinalIgnoreCase) &&
                   !string.IsNullOrWhiteSpace(snapshot.RepoTotalSize) &&
                   snapshot.RepoTotalSize != "..." &&
                   !string.Equals(snapshot.RepoTotalSize, "Size unknown", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryGetHeavyCache(
            string cacheKey,
            out (DateTime time, string remoteRevision, bool outdated, bool? incomplete) entry)
        {
            lock (_heavyCacheLock)
            {
                if (_heavyCache.TryGetValue(cacheKey, out entry) &&
                    (DateTime.UtcNow - entry.time).TotalSeconds < HeavyCacheTtlSeconds)
                {
                    return true;
                }
            }

            entry = default;
            return false;
        }

        private void StoreHeavyCache(string cacheKey, string remoteRevision, bool outdated, bool? incomplete)
        {
            lock (_heavyCacheLock)
            {
                _heavyCache[cacheKey] = (DateTime.UtcNow, remoteRevision, outdated, incomplete);
            }
        }

        public void Tick()
        {
            CaptureAppVersionOnMainThread();
            CapturePersistedSvnVersionOnMainThread();

            if (string.IsNullOrWhiteSpace(_svnVersionCached) &&
                !string.IsNullOrWhiteSpace(_persistedSvnVersion))
            {
                _svnVersionCached = _persistedSvnVersion;
            }

            if (IsInactive() || svnUI?.StatusInfoText == null)
                return;

            // FIX: prewarm rozlozony na klatki 3, 5, 7 i 9. Wczesniej
            // rozgrzewany byl tylko loading, wiec pierwszy render tresci
            // Updating po starcie placil za glify, tagi rich text i mesh
            // w klatce klikniecia Update, w trakcie lock-fetch.
            if (!_prewarmDone)
            {
                ++_tickCount;

                int stage = -1;
                if (_tickCount == 3)
                    stage = 0;
                else if (_tickCount == 5)
                    stage = 1;
                else if (_tickCount == 7)
                    stage = 2;
                else if (_tickCount == 9)
                {
                    stage = 3;
                    _prewarmDone = true;
                }

                if (stage >= 0)
                    PrewarmStatusText(stage);
            }

            string content;
            string lastRendered;

            lock (_renderLock)
            {
                content = _desiredContent;
                lastRendered = _lastRenderedContent;
            }

            if (!string.Equals(content, lastRendered, StringComparison.Ordinal))
            {
                try
                {
                    if (!string.Equals(svnUI.StatusInfoText.text, content, StringComparison.Ordinal))
                    {
                        var textWatch = System.Diagnostics.Stopwatch.StartNew();
                        svnUI.StatusInfoText.text = content;
                        textWatch.Stop();

                        if (textWatch.ElapsedMilliseconds >= 16)
                        {
                            LogWarningSafe(
                                $"[PERF] SVNBar Tick text set {textWatch.ElapsedMilliseconds} ms, " +
                                $"len={content.Length}, state={_state}");
                        }
                    }

                    lock (_renderLock)
                    {
                        _lastRenderedContent = content;
                    }
                }
                catch
                {
                    // Ignore UI errors during shutdown or object destruction.
                }
            }
        }

        private void SetContent(string content, string source)
        {
            if (IsInactive())
                return;

            string safeContent = content ?? string.Empty;

            lock (_renderLock)
            {
                if (!string.Equals(_desiredContent, safeContent, StringComparison.Ordinal))
                    _desiredContent = safeContent;
            }
        }

        public void SetLoadingContent(string projectName)
        {
            string name = string.IsNullOrWhiteSpace(projectName) ? "Project" : projectName;
            string content =
                $"<size=150%><color={SVNColors.BarUpdating}>●</color></size> " +
                $"<color={SVNColors.BarProject}><b>{name}</b></color> | " +
                $"<color={SVNColors.BarUpdating}>Loading project...</color>";

            SetContent(content, "SetLoadingContent");
        }

        public void ShowNoWorkingCopy(string projectName = null)
        {
            string name = string.IsNullOrWhiteSpace(projectName)
                ? "Project"
                : projectName;

            string content =
                $"<size=150%><color={SVNColors.BarBroken}>●</color></size> " +
                $"<color={SVNColors.BarProject}><b>{name}</b></color> | " +
                $"<color={SVNColors.Dim}>No working copy / repo unavailable</color>";

            SetContent(content, "ShowNoWorkingCopy");
        }

        public async Task ShowProjectInfo(
    SVNProject svnProject,
    string path,
    bool forceOutdatedCheck = false,
    bool isRefreshing = false)
        {
            if (IsInactive() || _state != BarState.Idle)
                return;

            if (string.IsNullOrWhiteSpace(path))
            {
                ShowNoWorkingCopy(svnProject?.projectName);
                return;
            }

            string cacheKey = NormalizeCacheKey(path);

            if (forceOutdatedCheck)
            {
                lock (_sizeCacheLock)
                {
                    _sizeCache.Remove(cacheKey);
                }

                _sizeScanForced = true;
                _heavyScanForced = true;
            }

            var requestCts = ReplaceSnapshotCts();
            CancellationToken token = requestCts.Token;

            try
            {
                if (IsInactive() ||
                    _state != BarState.Idle ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                var snapshot = await BuildSnapshotAsync(
                    svnProject,
                    path,
                    token,
                    scheduleHeavyData: false,
                    ownerCts: requestCts,
                    useCachedInfo: true).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (IsInactive() ||
                    _state != BarState.Idle ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                if (snapshot == null || !snapshot.IsValid)
                {
                    ShowNoWorkingCopy(
                        svnProject?.projectName ?? Path.GetFileName(path));

                    return;
                }

                SetCurrentSnapshotSafe(snapshot);

                SetContent(
                    BuildNormalContent(snapshot, isRefreshing),
                    "ShowProjectInfo");

                _ = FillHeavySnapshotDataAsync(
                    snapshot,
                    path,
                    cacheKey,
                    token,
                    requestCts);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (IsInactive() ||
                    token.IsCancellationRequested ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                LogErrorSafe($"[SVNBar] ShowProjectInfo failed: {ex.Message}");

                ShowNoWorkingCopy(
                    svnProject?.projectName ?? Path.GetFileName(path));
            }
        }

        public void RenderSnapshot(
            SVNProjectInfoSnapshot snapshot,
            bool isRefreshing = false)
        {
            if (IsInactive() ||
                _state != BarState.Idle ||
                snapshot == null)
            {
                return;
            }

            var current = GetCurrentSnapshotSafe();

            if (current != null &&
                !string.IsNullOrEmpty(current.RemoteRevision) &&
                string.IsNullOrEmpty(snapshot.RemoteRevision))
            {
                string currentPath = NormalizeCacheKey(current.WorkingDir);
                string incomingPath = NormalizeCacheKey(snapshot.WorkingDir);

                bool sameWorkingCopy =
                    !string.IsNullOrEmpty(currentPath) &&
                    !string.IsNullOrEmpty(incomingPath)
                        ? string.Equals(
                            currentPath,
                            incomingPath,
                            StringComparison.OrdinalIgnoreCase)
                        : string.Equals(
                            current.ProjectName,
                            snapshot.ProjectName,
                            StringComparison.OrdinalIgnoreCase);

                if (sameWorkingCopy)
                {
                    snapshot.RemoteRevision = current.RemoteRevision;
                    snapshot.IsOutdated = current.IsOutdated;
                    snapshot.CheckoutIncomplete = current.CheckoutIncomplete;
                    snapshot.UpdateInterrupted = current.UpdateInterrupted;
                    snapshot.UpdateInterruptedReason =
                        current.UpdateInterruptedReason;
                }
            }

            SetContent(
                BuildNormalContent(snapshot, isRefreshing),
                "RenderSnapshot");
        }

        public void RenderFromSnapshot(SVNProjectInfoSnapshot snapshot)
        {
            RenderSnapshot(snapshot);
        }

        public void BeginUpdate(string projectName)
        {
            if (IsInactive() || _state != BarState.Idle)
                return;

            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            var stepWatch = System.Diagnostics.Stopwatch.StartNew();

            _state = BarState.Updating;

            CancelSnapshotWork();
            long cancelMs = stepWatch.ElapsedMilliseconds;
            stepWatch.Restart();

            string workingDir = svnManager?.WorkingDir;
            var snapshot = GetCurrentSnapshotSafe();
            long getSnapshotMs = stepWatch.ElapsedMilliseconds;
            stepWatch.Restart();

            // FIX: snapshot z InitializeActiveProject juz ma metadata
            // tego projektu. Ensure z replaceIfDifferent robil przy
            // wczesnym kliknieciu synchroniczna robote na glownym watku,
            // mimo ze BeginUpdate potrzebuje snapshotu tylko do wyswietlenia.
            bool snapshotMatches =
                snapshot != null &&
                snapshot.IsValid &&
                (string.IsNullOrWhiteSpace(projectName) ||
                 string.Equals(
                     snapshot.ProjectName?.Trim(),
                     projectName.Trim(),
                     StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(workingDir) ||
                 string.Equals(
                     snapshot.WorkingDir?.Trim().TrimEnd('\\', '/'),
                     workingDir.Trim().TrimEnd('\\', '/'),
                     StringComparison.OrdinalIgnoreCase));

            long ensureMs = 0;
            if (!snapshotMatches)
            {
                EnsureSnapshotMetadataSafe(projectName, workingDir, replaceIfDifferent: true);
                snapshot = GetCurrentSnapshotSafe();
                ensureMs = stepWatch.ElapsedMilliseconds;
                stepWatch.Restart();
            }

            string size = snapshot?.WorkingCopySize ?? "...";
            string total = snapshot?.RepoTotalSize ?? "...";

            SetContent(
                BuildUpdatingContent(projectName, size, total),
                "BeginUpdate");
            long setContentMs = stepWatch.ElapsedMilliseconds;
            stepWatch.Restart();

            StartSizeMonitor(workingDir);
            long startMonitorMs = stepWatch.ElapsedMilliseconds;

            totalWatch.Stop();
            LogWarningSafe(
                $"[PERF] SVNBar BeginUpdate sync={totalWatch.ElapsedMilliseconds} ms, " +
                $"cancel={cancelMs} ms, getSnapshot={getSnapshotMs} ms, " +
                $"ensure={ensureMs} ms, setContent={setContentMs} ms, " +
                $"startMonitor={startMonitorMs} ms, " +
                $"snapshotMatches={snapshotMatches}, " +
                $"prewarmDone={_prewarmDone}, tick={_tickCount}");
        }

        public Task EndUpdate(SVNProjectInfoSnapshot snapshot, string projectName = null)
        {
            string workingDir = snapshot?.WorkingDir;

            if (string.IsNullOrWhiteSpace(workingDir))
                workingDir = svnManager?.WorkingDir;

            if (string.IsNullOrWhiteSpace(projectName))
                projectName = snapshot?.ProjectName;

            return EndUpdateCore(workingDir, projectName, snapshot);
        }

        public Task EndUpdate(string workingDir, string projectName = null)
        {
            return EndUpdateCore(workingDir, projectName, null);
        }

        private async Task EndUpdateCore(
    string workingDir,
    string projectName,
    SVNProjectInfoSnapshot fallbackSnapshotInput)
        {
            var endUpdateWatch = System.Diagnostics.Stopwatch.StartNew();

            if (IsInactive())
                return;

            if (string.IsNullOrWhiteSpace(workingDir))
                workingDir = svnManager?.WorkingDir;

            if (string.IsNullOrWhiteSpace(projectName))
                projectName = svnManager?.CurrentProject?.projectName;

            if (string.IsNullOrWhiteSpace(projectName))
                projectName = GetCurrentSnapshotSafe()?.ProjectName;

            _state = BarState.PostUpdate;
            StopSizeMonitor();
            CancelSnapshotWork();
            _checkoutIncomplete = false;

            bool hasReusableSnapshot = TryBuildReusablePostUpdateSnapshot(
                fallbackSnapshotInput,
                workingDir,
                projectName,
                out SVNProjectInfoSnapshot reusableSnapshot,
                out bool revisionUnchanged,
                out string reuseRejectReason);

            if (revisionUnchanged)
            {
                _sizeScanForced = false;
                _heavyScanForced = false;
            }
            else
            {
                ClearSizeCache();
            }

            var postUpdateCts = ReplaceSnapshotCts();
            var token = postUpdateCts.Token;
            string endUpdateSource = "unknown";

            try
            {
                SVNProjectInfoSnapshot snapshotToRender =
                    hasReusableSnapshot ? reusableSnapshot : null;

                if (snapshotToRender != null)
                {
                    if (!string.IsNullOrWhiteSpace(projectName))
                        snapshotToRender.ProjectName = projectName;

                    snapshotToRender.WorkingDir = workingDir;

                    string interruptReason =
                        svnManager?.GetUpdateInterruptedReason(workingDir);

                    snapshotToRender.UpdateInterrupted =
                        !string.IsNullOrEmpty(interruptReason);

                    snapshotToRender.UpdateInterruptedReason = interruptReason;
                }
                else if (!string.IsNullOrWhiteSpace(workingDir))
                {
                    var freshSnapshot = await BuildSnapshotAsync(
                            null,
                            workingDir,
                            token,
                            false,
                            postUpdateCts)
                        .ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();

                    if (!IsInactive() &&
                        IsCurrentSnapshotRequest(postUpdateCts) &&
                        freshSnapshot != null &&
                        freshSnapshot.IsValid)
                    {
                        if (!string.IsNullOrWhiteSpace(projectName))
                            freshSnapshot.ProjectName = projectName;

                        freshSnapshot.WorkingDir = workingDir;
                        freshSnapshot.RemoteRevision = null;
                        freshSnapshot.IsOutdated = false;
                        freshSnapshot.CheckoutIncomplete = false;

                        string interruptReason =
                            svnManager?.GetUpdateInterruptedReason(workingDir);

                        freshSnapshot.UpdateInterrupted =
                            !string.IsNullOrEmpty(interruptReason);

                        freshSnapshot.UpdateInterruptedReason = interruptReason;

                        snapshotToRender = freshSnapshot;
                    }
                }

                if (snapshotToRender == null)
                {
                    var fallbackSnapshot = fallbackSnapshotInput;

                    if (fallbackSnapshot != null &&
                        !string.IsNullOrWhiteSpace(fallbackSnapshot.WorkingDir) &&
                        !string.IsNullOrWhiteSpace(workingDir) &&
                        !string.Equals(
                            NormalizeCacheKey(fallbackSnapshot.WorkingDir),
                            NormalizeCacheKey(workingDir),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        fallbackSnapshot = null;
                    }

                    if (fallbackSnapshot == null)
                        fallbackSnapshot = GetCurrentSnapshotSafe();

                    if (fallbackSnapshot != null &&
                        !string.IsNullOrWhiteSpace(workingDir) &&
                        Directory.Exists(workingDir) &&
                        SvnPathUtils.IsInsideWorkingCopy(workingDir))
                    {
                        if (!string.IsNullOrWhiteSpace(projectName))
                            fallbackSnapshot.ProjectName = projectName;

                        fallbackSnapshot.WorkingDir = workingDir;
                        fallbackSnapshot.IsValid = true;
                        fallbackSnapshot.RemoteRevision = null;
                        fallbackSnapshot.IsOutdated = false;
                        fallbackSnapshot.CheckoutIncomplete = false;

                        string interruptReason =
                            svnManager?.GetUpdateInterruptedReason(workingDir);

                        fallbackSnapshot.UpdateInterrupted =
                            !string.IsNullOrEmpty(interruptReason);

                        fallbackSnapshot.UpdateInterruptedReason = interruptReason;

                        snapshotToRender = fallbackSnapshot;
                    }
                }

                token.ThrowIfCancellationRequested();

                if (IsInactive() || !IsCurrentSnapshotRequest(postUpdateCts))
                    return;

                if (snapshotToRender != null)
                {
                    SetCurrentSnapshotSafe(snapshotToRender);
                    SetContent(
                        BuildNormalContent(snapshotToRender, false),
                        "EndUpdate");
                }
                else
                {
                    ShowNoWorkingCopy(projectName);
                }

                endUpdateSource = hasReusableSnapshot
                    ? (revisionUnchanged ? "reused-unchanged" : "reused-fallback")
                    : "fresh-snapshot";

                LogWarningSafe(
                    $"[PERF] SVNBar EndUpdate source={endUpdateSource} " +
                    $"revision={snapshotToRender?.Revision ?? "unknown"}" +
                    (reuseRejectReason == null
                        ? string.Empty
                        : $" reason={reuseRejectReason}"));

                if (revisionUnchanged &&
                    snapshotToRender != null &&
                    snapshotToRender.IsValid &&
                    !string.IsNullOrWhiteSpace(workingDir))
                {
                    StoreHeavyCacheV2(
                        NormalizeCacheKey(workingDir),
                        snapshotToRender.RemoteRevision,
                        snapshotToRender.IsOutdated,
                        false);
                }

                if (!revisionUnchanged &&
                    !string.IsNullOrWhiteSpace(workingDir) &&
                    snapshotToRender != null &&
                    snapshotToRender.IsValid)
                {
                    _ = FillHeavySnapshotDataAsync(
                        snapshotToRender,
                        workingDir,
                        NormalizeCacheKey(workingDir),
                        token,
                        postUpdateCts,
                        null);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsInactive() &&
                    !token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(postUpdateCts))
                {
                    LogWarningSafe($"[SVNBar] EndUpdate failed: {ex.Message}");
                    ShowNoWorkingCopy(projectName);
                }
            }
            finally
            {
                if (_state == BarState.PostUpdate)
                    _state = BarState.Idle;

                LogWarningSafe(
                    $"[PERF] SVNBar EndUpdate total={endUpdateWatch.ElapsedMilliseconds} ms, " +
                    $"source={endUpdateSource}");
            }
        }

        private bool TryBuildReusablePostUpdateSnapshot(
    SVNProjectInfoSnapshot fallback,
    string workingDir,
    string projectName,
    out SVNProjectInfoSnapshot snapshot,
    out bool revisionUnchanged,
    out string rejectReason)
        {
            snapshot = null;
            revisionUnchanged = false;
            rejectReason = null;

            if (fallback == null)
            {
                rejectReason = "no-fallback";
                return false;
            }

            if (!fallback.IsValid)
            {
                rejectReason = "fallback-invalid";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(fallback.WorkingDir) &&
                !string.IsNullOrWhiteSpace(workingDir) &&
                !string.Equals(
                    NormalizeCacheKey(fallback.WorkingDir),
                    NormalizeCacheKey(workingDir),
                    StringComparison.OrdinalIgnoreCase))
            {
                rejectReason = "working-dir-mismatch";
                return false;
            }

            if (!long.TryParse(fallback.Revision?.Trim(), out long fallbackRevision))
            {
                rejectReason = "revision-unknown";
                return false;
            }

            var current = GetCurrentSnapshotSafe();
            bool sameAsCurrent = ReferenceEquals(fallback, current);

            bool currentSameWc = current != null &&
                (string.IsNullOrWhiteSpace(current.WorkingDir) ||
                 string.Equals(
                     NormalizeCacheKey(current.WorkingDir),
                     NormalizeCacheKey(workingDir),
                     StringComparison.OrdinalIgnoreCase));

            long currentRevision = 0;
            bool hasCurrentRevision = currentSameWc &&
                long.TryParse(current.Revision?.Trim(), out currentRevision);

            bool identityChanged = currentSameWc &&
                (HasKnownDifferentBarValue(fallback.Branch, current.Branch) ||
                 HasKnownDifferentBarValue(fallback.Url, current.Url) ||
                 HasKnownDifferentBarValue(fallback.RelativeUrl, current.RelativeUrl));

            if (sameAsCurrent)
            {
                // SVNUpdate przekazuje manager.CurrentSnapshot po
                // podmianie rewizji, wiec porownanie z current nic
                // nie mowi. Stan sprzed update trzyma persystowany
                // cache info.
                var persisted = ReadPersistedInfoCache(workingDir);

                long persistedRevision = 0;
                bool hasPersistedRevision = persisted != null &&
                    long.TryParse(
                        KnownBarValue(GetCacheValue(persisted, "Revision")),
                        out persistedRevision);

                bool persistedIdentityChanged = persisted != null &&
                    (HasKnownDifferentBarValue(
                         fallback.RelativeUrl,
                         GetCacheValue(persisted, "RelativeUrl")) ||
                     HasKnownDifferentBarValue(
                         fallback.Url,
                         GetCacheValue(persisted, "Url")));

                revisionUnchanged = hasPersistedRevision &&
                    persistedRevision == fallbackRevision &&
                    !persistedIdentityChanged;
            }
            else
            {
                revisionUnchanged = hasCurrentRevision &&
                    currentRevision == fallbackRevision &&
                    !identityChanged;
            }

            // Przy zmianie rewizji autor i data musza pochodzic
            // z przekazanego snapshotu, inaczej pokazalibysmy stare.
            string author = KnownBarValue(fallback.Author) ??
                (revisionUnchanged && currentSameWc
                    ? KnownBarValue(current.Author)
                    : null);

            if (author == null)
            {
                rejectReason = "author-unknown";
                return false;
            }

            string date = KnownBarValue(fallback.Date) ??
                (revisionUnchanged && currentSameWc
                    ? KnownBarValue(current.Date)
                    : null);

            if (date == null)
            {
                rejectReason = "date-unknown";
                return false;
            }

            string branch = KnownBarValue(fallback.Branch);

            if (branch == null)
            {
                string source = KnownBarValue(fallback.RelativeUrl) ??
                    KnownBarValue(fallback.Url);

                if (source != null)
                    branch = KnownBarValue(ExtractBranchName(source));
            }

            if (branch == null && currentSameWc)
                branch = KnownBarValue(current.Branch);

            if (branch == null)
            {
                rejectReason = "branch-unknown";
                return false;
            }

            string server = KnownBarValue(fallback.Server);

            if (server == null && currentSameWc)
                server = KnownBarValue(current.Server);

            if (server == null)
            {
                string url = KnownBarValue(fallback.Url) ??
                    (currentSameWc ? KnownBarValue(current.Url) : null);

                server = url == null ? "unknown" : ExtractServerHost(url);
            }

            string remoteRevision = KnownBarValue(fallback.RemoteRevision);

            if (remoteRevision == null && revisionUnchanged && currentSameWc)
                remoteRevision = KnownBarValue(current.RemoteRevision);

            bool isOutdated = false;

            if (remoteRevision != null)
            {
                if (long.TryParse(remoteRevision, out long remoteNumber) &&
                    remoteNumber >= fallbackRevision)
                {
                    isOutdated = remoteNumber > fallbackRevision;
                }
                else
                {
                    remoteRevision = null;
                }
            }

            snapshot = new SVNProjectInfoSnapshot
            {
                ProjectName = KnownBarValue(projectName) ??
                    KnownBarValue(fallback.ProjectName) ??
                    (currentSameWc ? KnownBarValue(current.ProjectName) : null) ??
                    "Project",
                WorkingDir = workingDir,
                Revision = fallbackRevision.ToString(),
                Author = author,
                Date = date,
                Branch = branch,
                Server = server,
                RelativeUrl = KnownBarValue(fallback.RelativeUrl) ??
                    (currentSameWc ? KnownBarValue(current.RelativeUrl) : null) ??
                    "unknown",
                Url = KnownBarValue(fallback.Url) ??
                    (currentSameWc ? KnownBarValue(current.Url) : null) ??
                    "unknown",
                RepoRoot = KnownBarValue(fallback.RepoRoot) ??
                    (currentSameWc ? KnownBarValue(current.RepoRoot) : null) ??
                    "unknown",
                WorkingCopySize = PickKnownSize(
                    fallback.WorkingCopySize,
                    currentSameWc ? current.WorkingCopySize : null),
                RepoTotalSize = PickKnownSize(
                    fallback.RepoTotalSize,
                    currentSameWc ? current.RepoTotalSize : null),
                CurrentUser = KnownBarValue(fallback.CurrentUser) ??
                    KnownBarValue(svnManager?.CurrentUserName) ??
                    (currentSameWc ? KnownBarValue(current.CurrentUser) : null) ??
                    "Unknown",
                AppVersion = KnownBarValue(fallback.AppVersion) ??
                    KnownBarValue(_cachedAppVersion) ??
                    (currentSameWc ? KnownBarValue(current.AppVersion) : null) ??
                    "unknown",
                SvnVersion = KnownBarValue(fallback.SvnVersion) ??
                    KnownBarValue(_svnVersionCached) ??
                    (currentSameWc ? KnownBarValue(current.SvnVersion) : null) ??
                    "...",
                RemoteRevision = remoteRevision,
                IsOutdated = isOutdated,
                CheckoutIncomplete = false,
                UpdateInterrupted = false,
                UpdateInterruptedReason = null,
                IsValid = true
            };

            // Cache info ma od teraz trzymac stan po update, inaczej
            // nastepny skip porownalby sie ze stara rewizja.
            WritePersistedInfoCache(workingDir, snapshot);

            return true;
        }

        private static string KnownBarValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string trimmed = value.Trim();

            if (trimmed == "..." ||
                string.Equals(trimmed, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return trimmed;
        }

        private static bool HasKnownDifferentBarValue(string first, string second)
        {
            string a = KnownBarValue(first);
            string b = KnownBarValue(second);

            return a != null &&
                   b != null &&
                   !string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static string PickKnownSize(string first, string second)
        {
            foreach (string candidate in new[] { first, second })
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;

                string trimmed = candidate.Trim();

                if (trimmed != "..." &&
                    !string.Equals(trimmed, "Size unknown", StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed;
                }
            }

            return "...";
        }

        public void EndUpdateFailed(SVNProjectInfoSnapshot fallbackSnapshot = null)
        {
            if (IsInactive())
                return;

            _state = BarState.PostUpdate;
            StopSizeMonitor();
            CancelSnapshotWork();
            ClearSizeCache();

            var refreshCts = ReplaceSnapshotCts();

            string workingDir = fallbackSnapshot?.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir))
                workingDir = svnManager?.WorkingDir;

            string projectName = fallbackSnapshot?.ProjectName;
            if (string.IsNullOrWhiteSpace(projectName))
                projectName = svnManager?.CurrentProject?.projectName;

            var oldSnapshot = fallbackSnapshot ?? GetCurrentSnapshotSafe();

            if (oldSnapshot != null && oldSnapshot.IsValid)
            {
                if (!string.IsNullOrWhiteSpace(workingDir))
                    oldSnapshot.WorkingDir = workingDir;

                if (!string.IsNullOrWhiteSpace(projectName))
                    oldSnapshot.ProjectName = projectName;

                SetCurrentSnapshotSafe(oldSnapshot);
                SetContent(
                    BuildNormalContent(oldSnapshot, false),
                    "EndUpdateFailed");
            }

            _ = RefreshAfterFailedUpdateAsync(
                workingDir,
                projectName,
                oldSnapshot,
                refreshCts);
        }

        private async Task RefreshAfterFailedUpdateAsync(
            string workingDir,
            string projectName,
            SVNProjectInfoSnapshot oldSnapshot,
            CancellationTokenSource refreshCts)
        {
            if (refreshCts == null)
                return;

            var token = refreshCts.Token;

            try
            {
                if (IsInactive() || string.IsNullOrWhiteSpace(workingDir))
                {
                    if (oldSnapshot == null || !oldSnapshot.IsValid)
                        ShowNoWorkingCopy(projectName);

                    return;
                }

                var freshSnapshot = await BuildSnapshotAsync(
                        null,
                        workingDir,
                        token,
                        false,
                        refreshCts)
                    .ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (IsInactive() || !IsCurrentSnapshotRequest(refreshCts))
                    return;

                SVNProjectInfoSnapshot snapshotToRender =
                    freshSnapshot != null && freshSnapshot.IsValid
                        ? freshSnapshot
                        : oldSnapshot != null && oldSnapshot.IsValid
                            ? oldSnapshot
                            : null;

                if (snapshotToRender == null)
                {
                    ShowNoWorkingCopy(projectName);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(projectName))
                    snapshotToRender.ProjectName = projectName;

                snapshotToRender.WorkingDir = workingDir;

                // Po nieudanym update zachowujemy poprzedni stan
                // remote / incomplete / interrupted, dopoki FillHeavy
                // nie potwierdzi nowego.
                if (!ReferenceEquals(snapshotToRender, oldSnapshot) &&
                    oldSnapshot != null)
                {
                    if (string.IsNullOrEmpty(snapshotToRender.RemoteRevision))
                    {
                        snapshotToRender.RemoteRevision = oldSnapshot.RemoteRevision;
                        snapshotToRender.IsOutdated = oldSnapshot.IsOutdated;
                    }

                    if (oldSnapshot.CheckoutIncomplete)
                        snapshotToRender.CheckoutIncomplete = true;

                    if (oldSnapshot.UpdateInterrupted &&
                        !snapshotToRender.UpdateInterrupted)
                    {
                        snapshotToRender.UpdateInterrupted = true;
                        snapshotToRender.UpdateInterruptedReason =
                            oldSnapshot.UpdateInterruptedReason;
                    }
                }

                _checkoutIncomplete = snapshotToRender.CheckoutIncomplete;

                SetCurrentSnapshotSafe(snapshotToRender);
                SetContent(
                    BuildNormalContent(snapshotToRender, false),
                    "RefreshAfterFailed");

                _ = FillHeavySnapshotDataAsync(
                    snapshotToRender,
                    workingDir,
                    NormalizeCacheKey(workingDir),
                    token,
                    refreshCts,
                    null);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsInactive() && !token.IsCancellationRequested)
                    LogWarningSafe($"[SVNBar] Refresh after failed update failed: {ex.Message}");
            }
            finally
            {
                // FIX: jak w EndUpdate, PostUpdate zawsze schodzi.
                if (_state == BarState.PostUpdate)
                    _state = BarState.Idle;
            }
        }

        private async Task RefreshAfterFailedUpdateAsync(
    SVNProjectInfoSnapshot oldSnapshot,
    string workingDir,
    CancellationTokenSource refreshCts)
        {
            CancellationToken token = refreshCts.Token;

            try
            {
                SVNProjectInfoSnapshot snapshot = null;

                if (!string.IsNullOrWhiteSpace(workingDir))
                {
                    snapshot = await BuildSnapshotAsync(
                        null,
                        workingDir,
                        token,
                        scheduleHeavyData: false,
                        ownerCts: refreshCts).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();

                if (IsInactive() || !IsCurrentSnapshotRequest(refreshCts))
                    return;

                if (snapshot != null && snapshot.IsValid)
                {
                    snapshot.WorkingDir = workingDir;

                    if (!string.IsNullOrWhiteSpace(oldSnapshot?.ProjectName))
                        snapshot.ProjectName = oldSnapshot.ProjectName;

                    if (string.IsNullOrEmpty(snapshot.RemoteRevision) &&
                        !string.IsNullOrEmpty(oldSnapshot?.RemoteRevision))
                    {
                        snapshot.RemoteRevision = oldSnapshot.RemoteRevision;
                        snapshot.IsOutdated = oldSnapshot.IsOutdated;
                    }

                    if (oldSnapshot != null &&
                        oldSnapshot.CheckoutIncomplete &&
                        !snapshot.CheckoutIncomplete)
                    {
                        snapshot.CheckoutIncomplete = true;
                        snapshot.IsOutdated = false;
                        _checkoutIncomplete = true;
                    }

                    if (oldSnapshot != null &&
                        oldSnapshot.UpdateInterrupted &&
                        !snapshot.UpdateInterrupted)
                    {
                        snapshot.UpdateInterrupted = true;
                        snapshot.UpdateInterruptedReason =
                            oldSnapshot.UpdateInterruptedReason;
                    }

                    SetCurrentSnapshotSafe(snapshot);

                    SetContent(
                        BuildNormalContent(snapshot, false),
                        "EndUpdateFailed-Fresh");

                    string cacheKey = NormalizeCacheKey(workingDir);

                    _ = FillHeavySnapshotDataAsync(
                        snapshot,
                        workingDir,
                        cacheKey,
                        token,
                        refreshCts);
                }
                else if (oldSnapshot != null)
                {
                    string fallbackPath =
                        !string.IsNullOrWhiteSpace(oldSnapshot.WorkingDir)
                            ? oldSnapshot.WorkingDir
                            : workingDir;

                    bool validWorkingCopy =
                        !string.IsNullOrWhiteSpace(fallbackPath) &&
                        Directory.Exists(fallbackPath) &&
                        SVNAssetLocator.IsWorkingCopy(fallbackPath);

                    oldSnapshot.WorkingDir = fallbackPath;
                    oldSnapshot.IsValid = validWorkingCopy;

                    SetCurrentSnapshotSafe(oldSnapshot);

                    if (validWorkingCopy)
                    {
                        SetContent(
                            BuildNormalContent(oldSnapshot, false),
                            "EndUpdateFailed-Fallback");

                        string cacheKey = NormalizeCacheKey(fallbackPath);

                        _ = FillHeavySnapshotDataAsync(
                            oldSnapshot,
                            fallbackPath,
                            cacheKey,
                            token,
                            refreshCts);
                    }
                    else
                    {
                        ShowNoWorkingCopy(oldSnapshot.ProjectName);
                    }
                }
                else
                {
                    ShowNoWorkingCopy();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogWarningSafe($"[SVNBar] Refresh after failed update failed: {ex.Message}");

                if (!IsInactive() &&
                    !token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(refreshCts) &&
                    oldSnapshot != null)
                {
                    SetCurrentSnapshotSafe(oldSnapshot);

                    SetContent(
                        BuildNormalContent(oldSnapshot, false),
                        "EndUpdateFailed-ErrorFallback");
                }
            }
            finally
            {
                if (!token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(refreshCts) &&
                    _state == BarState.PostUpdate)
                {
                    _state = BarState.Idle;
                }
            }
        }

        private string BuildUpdatingContent(
            string projectName,
            string workingSize,
            string totalSize)
        {
            var snapshot = GetCurrentSnapshotSafe();

            string user = snapshot?.CurrentUser ?? "...";
            string branch = snapshot?.Branch ?? "...";
            string rev = snapshot?.Revision ?? "...";
            string svnVer = snapshot?.SvnVersion;

            if (string.IsNullOrWhiteSpace(svnVer) || svnVer == "...")
            {
                svnVer = string.IsNullOrWhiteSpace(_svnVersionCached)
                    ? "..."
                    : _svnVersionCached;
            }

            projectName = string.IsNullOrWhiteSpace(projectName)
                ? "Project"
                : projectName;

            return
                $"<size=150%><color={SVNColors.BarUpdating}>●</color></size> " +
                $"<color={SVNColors.BarProject}><b>{projectName}</b> ({FormatSizeDisplay(workingSize, totalSize)})</color> | " +
                $"<color={SVNColors.BarHeader}>User:</color> <color={SVNColors.Info}>{user}</color> | " +
                $"<color={SVNColors.BarHeader}>Branch:</color> <color={SVNColors.Info}>{branch}</color> | " +
                $"<color={SVNColors.BarHeader}>Rev:</color> <color={SVNColors.Info}>{rev}</color> | " +
                $"<color={SVNColors.Info}>SVN: {svnVer}</color>" +
                $" | <color={SVNColors.BarUpdating}>Updating...</color>";
        }

        private string BuildNormalContent(
    SVNProjectInfoSnapshot snapshot,
    bool isRefreshing)
        {
            if (snapshot == null)
            {
                return
                    $"<size=150%><color={SVNColors.BarBroken}>●</color></size> " +
                    $"<color={SVNColors.BarProject}><b>Project</b></color> | " +
                    $"<color={SVNColors.Dim}>No working copy / repo unavailable</color>";
            }

            string workingDir =
                !string.IsNullOrWhiteSpace(snapshot.WorkingDir)
                    ? snapshot.WorkingDir
                    : svnManager?.WorkingDir;

            string projectName =
                !string.IsNullOrWhiteSpace(snapshot.ProjectName)
                    ? snapshot.ProjectName
                    : (svnManager?.CurrentProject?.projectName ?? "Project");

            string revision =
                string.IsNullOrWhiteSpace(snapshot.Revision)
                    ? "unknown"
                    : snapshot.Revision;

            // FIX: bez Directory.Exists / IsWorkingCopy / PlayerPrefs przy
            // kazdym renderze. Snapshot buduje sie z svn info i to on
            // decyduje o IsValid; brak WC wykrywa RefreshStatus managera.
            bool repoBroken =
                string.IsNullOrWhiteSpace(workingDir) ||
                !snapshot.IsValid ||
                revision == "unknown";

            if (repoBroken)
            {
                return
                    $"<size=150%><color={SVNColors.BarBroken}>●</color></size> " +
                    $"<color={SVNColors.BarProject}><b>{projectName}</b></color> | " +
                    $"<color={SVNColors.Dim}>No working copy / repo unavailable</color>";
            }

            bool interrupted = snapshot.UpdateInterrupted;

            bool checkoutIncomplete =
                snapshot.CheckoutIncomplete ||
                _checkoutIncomplete;

            string headValue =
                !string.IsNullOrEmpty(snapshot.RemoteRevision) &&
                snapshot.RemoteRevision != "unknown"
                    ? snapshot.RemoteRevision
                    : null;

            long localRevNum = 0;
            long remoteRevNum = 0;
            bool hasLocalRev = long.TryParse(revision, out localRevNum);
            bool hasRemoteRev = headValue != null && long.TryParse(headValue, out remoteRevNum);
            bool hasValidRevs = hasLocalRev && hasRemoteRev;

            bool actuallyOutdated =
                !checkoutIncomplete &&
                ((hasValidRevs && remoteRevNum > localRevNum) ||
                 (snapshot.IsOutdated && (!hasValidRevs || remoteRevNum >= localRevNum)));

            string statusColor;

            if (isRefreshing)
                statusColor = SVNColors.BarRefreshing;
            else if (interrupted || checkoutIncomplete)
                statusColor = SVNColors.BarInterrupted;
            else if (actuallyOutdated)
                statusColor = SVNColors.BarOutdated;
            else
                statusColor = SVNColors.BarNormal;

            string dateValue = snapshot.Date ?? "";

            string shortDate =
                !string.IsNullOrWhiteSpace(dateValue) &&
                dateValue != "unknown"
                    ? dateValue.Split('(')[0].Trim()
                    : "no dates";

            string displayRevision = revision;

            if (interrupted)
            {
                // Tylko w stanie interrupted czytamy marker z prefsow.
                string preRev =
                    svnManager?.GetUpdateInterruptedPreRev(workingDir);

                if (!string.IsNullOrEmpty(preRev) &&
                    preRev != "unknown")
                {
                    displayRevision = preRev;
                }
            }

            string revDisplay;

            if (interrupted)
            {
                string headPart =
                    headValue != null
                        ? $" (HEAD: {headValue})"
                        : "";

                revDisplay =
                    $"<color={SVNColors.BarInterrupted}><b>{displayRevision}</b>{headPart}</color>";
            }
            else if (checkoutIncomplete)
            {
                string localPart = $"<b>{revision}</b> (incomplete)";
                string headPart = headValue != null ? $" / {headValue}" : string.Empty;
                revDisplay =
                    $"<color={SVNColors.BarInterrupted}>{localPart}{headPart}</color>";
            }
            else if (actuallyOutdated)
            {
                revDisplay =
                    $"<color={SVNColors.BarOutdated}><b>{revision}</b> (HEAD: {headValue ?? "unknown"})</color>";
            }
            else
            {
                revDisplay = revision;
            }

            string currentUser = snapshot.CurrentUser ?? "Unknown";
            string branch = snapshot.Branch ?? "unknown";
            string author = snapshot.Author ?? "unknown";
            string server = snapshot.Server ?? "unknown";
            string appVersion = snapshot.AppVersion ?? "unknown";
            string svnVersion = snapshot.SvnVersion;

            if (string.IsNullOrWhiteSpace(svnVersion) || svnVersion == "...")
            {
                svnVersion = string.IsNullOrWhiteSpace(_svnVersionCached)
                    ? "..."
                    : _svnVersionCached;
            }

            string sizePart = FormatSizeDisplay(snapshot.WorkingCopySize, snapshot.RepoTotalSize);

            return
                $"<size=150%><color={statusColor}>●</color></size> " +
                $"<color={SVNColors.BarProject}><b>{projectName}</b> ({sizePart})</color> | " +
                $"<color={SVNColors.BarHeader}>User:</color> <color={SVNColors.Info}>{currentUser}</color> | " +
                $"<color={SVNColors.BarHeader}>Branch:</color> <color={SVNColors.Info}>{branch}</color> | " +
                $"<color={SVNColors.BarHeader}>Rev:</color> <color={SVNColors.Info}>{revDisplay}</color> | " +
                $"<color={SVNColors.BarHeader}>By:</color> <color={SVNColors.Info}>{author}</color> | " +
                $"<color={SVNColors.Info}>{shortDate}</color> | " +
                $"<color={SVNColors.Info}>Srv: {server}</color> | " +
                $"<color={SVNColors.Info}>App: {appVersion}</color> | " +
                $"<color={SVNColors.Info}>SVN: {svnVersion}</color>";
        }

        private static (string WorkingSize, string TotalSize) NormalizeSizePair(
            (string WorkingSize, string TotalSize) sizes,
            string fallbackWorking = "...",
            string fallbackTotal = "...")
        {
            string working =
                !string.IsNullOrWhiteSpace(sizes.WorkingSize) &&
                !string.Equals(sizes.WorkingSize, "Size unknown", StringComparison.OrdinalIgnoreCase)
                    ? sizes.WorkingSize.Trim()
                    : (string.IsNullOrWhiteSpace(fallbackWorking) ? "..." : fallbackWorking.Trim());

            string total =
                !string.IsNullOrWhiteSpace(sizes.TotalSize) &&
                !string.Equals(sizes.TotalSize, "Size unknown", StringComparison.OrdinalIgnoreCase)
                    ? sizes.TotalSize.Trim()
                    : (string.IsNullOrWhiteSpace(fallbackTotal) ? "..." : fallbackTotal.Trim());

            return (working, total);
        }

        public void MarkCheckoutIncomplete(
    SVNProjectInfoSnapshot fallbackSnapshot,
    bool incomplete = true)
        {
            if (IsInactive())
                return;

            _checkoutIncomplete = incomplete;

            var target = fallbackSnapshot ?? GetCurrentSnapshotSafe();
            if (target != null)
            {
                lock (_snapshotLock)
                {
                    target.CheckoutIncomplete = incomplete;
                    if (incomplete)
                        target.IsOutdated = false;
                }
            }

            EndUpdateFailed(target);
        }

        public void ClearSizeCache()
        {
            lock (_sizeCacheLock)
            {
                _sizeCache.Clear();
            }

            // FIX: wyczyszczenie cache oznacza, ze nastepny FillHeavy ma
            // naprawde przeskanowac rozmiar i stan zdalny (update, switch,
            // reczny refresh). Bez flagi cache z zapisanych rozmiarow
            // blokowalby skan na stale.
            _sizeScanForced = true;
            _heavyScanForced = true;
        }

        public async Task<(string WorkingSize, string TotalSize)> GetFolderSizesAsync(
            string path,
            CancellationToken token = default)
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (_disposed || !Directory.Exists(path))
                        return ("0 MB", "0 MB");

                    long workingBytes = 0;
                    long totalBytes = 0;

                    int fileCount = 0;

                    var options = new EnumerationOptions
                    {
                        IgnoreInaccessible = true,
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.System
                    };

                    foreach (var fi in new DirectoryInfo(path).EnumerateFiles("*", options))
                    {
                        try
                        {
                            long length = fi.Length;
                            totalBytes += length;

                            bool isSvn = false;
                            if (fi.FullName.IndexOf(".svn", StringComparison.OrdinalIgnoreCase) >= 0)
                                isSvn = SvnPathUtils.IsInsideSvnAdminDir(fi.FullName);

                            if (!isSvn)
                                workingBytes += length;
                        }
                        catch
                        {
                        }

                        if ((++fileCount & 0x3F) == 0)
                        {
                            if (_disposed)
                                throw new OperationCanceledException();

                            token.ThrowIfCancellationRequested();
                        }
                    }

                    token.ThrowIfCancellationRequested();

                    return (
                        SvnPathUtils.FormatBytes(workingBytes),
                        SvnPathUtils.FormatBytes(totalBytes));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return ("Size unknown", "Size unknown");
                }
            }, token).ConfigureAwait(false);
        }

        public async Task<string> GetFolderSizeAsync(
            string path,
            CancellationToken token = default,
            bool includeSvnTemp = false)
        {
            var sizes = await GetFolderSizesAsync(path, token).ConfigureAwait(false);

            return includeSvnTemp
                ? sizes.TotalSize
                : sizes.WorkingSize;
        }

        private string GetWorkingCopyRootForMonitor(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            lock (_wcRootCacheLock)
            {
                if (!string.IsNullOrEmpty(_wcRootCache.path) &&
                    string.Equals(_wcRootCache.path, path, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(_wcRootCache.root) &&
                    Directory.Exists(_wcRootCache.root))
                {
                    return _wcRootCache.root;
                }
            }

            string root = null;
            try { root = SvnPathUtils.FindWorkingCopyRoot(path); }
            catch { }

            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                lock (_wcRootCacheLock)
                {
                    _wcRootCache = (path, root);
                }

                return root;
            }

            return path;
        }

        public async Task<string> GetWorkingCopyRootAsync(
            string path,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            token.ThrowIfCancellationRequested();

            lock (_wcRootCacheLock)
            {
                if (!string.IsNullOrEmpty(_wcRootCache.path) &&
                    string.Equals(_wcRootCache.path, path, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(_wcRootCache.root) &&
                    Directory.Exists(_wcRootCache.root))
                {
                    return _wcRootCache.root;
                }
            }

            string root = null;

            try
            {
                string raw = await SvnRunner.RunAsync(
                    "info --show-item wc-root",
                    path,
                    token: token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (!string.IsNullOrWhiteSpace(raw) &&
                    raw.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0 &&
                    raw.IndexOf("svn: E", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string candidate = raw.Trim();
                    if (Directory.Exists(candidate))
                        root = candidate;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                try
                {
                    string localRoot = SvnPathUtils.FindWorkingCopyRoot(path);
                    if (!string.IsNullOrWhiteSpace(localRoot) && Directory.Exists(localRoot))
                        root = localRoot;
                }
                catch
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(root))
            {
                lock (_wcRootCacheLock)
                {
                    _wcRootCache = (path, root);
                }

                return root;
            }

            return path;
        }

        public async Task<(string WorkingSize, string TotalSize)> GetSizesForNestedAsync(
            string projectPath,
            string wcRoot,
            CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(projectPath))
                return ("Size unknown", "Size unknown");

            if (string.IsNullOrWhiteSpace(wcRoot) ||
                string.Equals(projectPath, wcRoot, StringComparison.OrdinalIgnoreCase))
            {
                return await GetFolderSizesAsync(projectPath, token).ConfigureAwait(false);
            }

            string projectNorm = NormalizeCacheKey(projectPath);
            string wcNorm = NormalizeCacheKey(wcRoot);

            bool isNested = projectNorm.StartsWith(
                wcNorm + "/",
                StringComparison.OrdinalIgnoreCase);

            if (isNested)
            {
                return await Task.Run(
                    () => ComputeNestedSizes(wcRoot, projectPath, token),
                    token).ConfigureAwait(false);
            }

            var workingOnly = await GetFolderSizesAsync(projectPath, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var totalOnly = await GetFolderSizesAsync(wcRoot, token).ConfigureAwait(false);

            return (workingOnly.WorkingSize, totalOnly.TotalSize);
        }

        private (string WorkingSize, string TotalSize) ComputeNestedSizes(
            string wcRoot,
            string projectPath,
            CancellationToken token)
        {
            try
            {
                if (_disposed ||
                    !Directory.Exists(wcRoot) ||
                    !Directory.Exists(projectPath))
                {
                    return ("Size unknown", "Size unknown");
                }

                long workingBytes = 0;
                long totalBytes = 0;

                int fileCount = 0;

                string projectNative = projectPath
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar)
                    .TrimEnd(Path.DirectorySeparatorChar);

                string projectPrefix = projectNative + Path.DirectorySeparatorChar;

                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.System
                };

                foreach (var fi in new DirectoryInfo(wcRoot).EnumerateFiles("*", options))
                {
                    try
                    {
                        long length = fi.Length;
                        totalBytes += length;

                        string full = fi.FullName;

                        bool underProject =
                            string.Equals(full, projectNative, StringComparison.OrdinalIgnoreCase) ||
                            full.StartsWith(projectPrefix, StringComparison.OrdinalIgnoreCase);

                        if (underProject)
                        {
                            bool isSvn = false;
                            if (full.IndexOf(".svn", StringComparison.OrdinalIgnoreCase) >= 0)
                                isSvn = SvnPathUtils.IsInsideSvnAdminDir(full);

                            if (!isSvn)
                                workingBytes += length;
                        }
                    }
                    catch
                    {
                    }

                    if ((++fileCount & 0x3F) == 0)
                    {
                        if (_disposed)
                            throw new OperationCanceledException();

                        token.ThrowIfCancellationRequested();
                    }
                }

                token.ThrowIfCancellationRequested();

                return (
                    SvnPathUtils.FormatBytes(workingBytes),
                    SvnPathUtils.FormatBytes(totalBytes));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return ("Size unknown", "Size unknown");
            }
        }

        private void StartSizeMonitor(string workingDir)
        {
            var newMonitorCts = new CancellationTokenSource();

            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                newMonitorCts);

            CancelLaterOffMainThread(oldMonitorCts, "monitor");

            if (!string.IsNullOrWhiteSpace(workingDir) && !IsInactive())
            {
                _ = RunSizeMonitor(
                    workingDir,
                    newMonitorCts.Token);
            }
        }

        private void StopSizeMonitor()
        {
            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                null);

            CancelLaterOffMainThread(oldMonitorCts, "monitor");
        }

        private async Task RunSizeMonitor(
    string path,
    CancellationToken token)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path) || IsInactive())
                    return;

                await Task.Delay(MonitorInitialDelayMs, token).ConfigureAwait(false);

                string wcRoot = GetWorkingCopyRootForMonitor(path);
                string cacheKey = NormalizeCacheKey(path);

                while (!token.IsCancellationRequested &&
                       !IsInactive() &&
                       _state == BarState.Updating)
                {
                    if (!Directory.Exists(path))
                    {
                        await Task.Delay(MonitorBusyDelayMs, token).ConfigureAwait(false);
                        continue;
                    }

                    // FIX: bez warunku ActiveOperationsCount > 0.
                    // Podczas update licznik jest zawsze > 0, wiec monitor
                    // nigdy nie skanowal. Skan rozmiaru to filesystem,
                    // nie proces svn.
                    if (Interlocked.Exchange(ref _monitorScanFlag, 1) == 1)
                    {
                        await Task.Delay(MonitorBusyDelayMs, token).ConfigureAwait(false);
                        continue;
                    }

                    try
                    {
                        var sizes = await GetSizesForNestedAsync(
                            path,
                            wcRoot,
                            token).ConfigureAwait(false);

                        token.ThrowIfCancellationRequested();

                        if (IsInactive() || _state != BarState.Updating)
                            break;

                        if (IsValidSizePair(sizes.WorkingSize, sizes.TotalSize))
                        {
                            var snapshot = GetCurrentSnapshotSafe();

                            if (snapshot != null && snapshot.IsValid)
                            {
                                string snapshotPath = NormalizeCacheKey(snapshot.WorkingDir);

                                bool sameWorkingCopy =
                                    string.IsNullOrEmpty(snapshotPath) ||
                                    string.Equals(snapshotPath, cacheKey, StringComparison.OrdinalIgnoreCase);

                                if (sameWorkingCopy)
                                {
                                    bool changed;
                                    string projectName;

                                    lock (_snapshotLock)
                                    {
                                        changed =
                                            snapshot.WorkingCopySize != sizes.WorkingSize ||
                                            snapshot.RepoTotalSize != sizes.TotalSize;

                                        snapshot.WorkingCopySize = sizes.WorkingSize;
                                        snapshot.RepoTotalSize = sizes.TotalSize;
                                        projectName = snapshot.ProjectName;
                                    }

                                    lock (_sizeCacheLock)
                                    {
                                        _sizeCache[cacheKey] = (
                                            DateTime.UtcNow,
                                            sizes.WorkingSize,
                                            sizes.TotalSize);
                                    }

                                    if (changed)
                                    {
                                        SetContent(
                                            BuildUpdatingContent(
                                                projectName,
                                                sizes.WorkingSize,
                                                sizes.TotalSize),
                                            "Monitor");
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogWarningSafe($"[SVNBar] Size monitor scan failed: {ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _monitorScanFlag, 0);
                    }

                    await Task.Delay(MonitorIntervalMs, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogWarningSafe($"[SVNBar] Size monitor stopped: {ex.Message}");
            }
        }

        public async Task<(string WorkingSize, string TotalSize)> GetSizesWithCacheAsync(
    string path,
    CancellationToken token = default)
        {
            if (IsInactive() || string.IsNullOrWhiteSpace(path))
                return ("...", "...");

            token.ThrowIfCancellationRequested();

            string cacheKey = NormalizeCacheKey(path);

            lock (_sizeCacheLock)
            {
                if (!_sizeScanForced &&
                    _sizeCache.TryGetValue(cacheKey, out var cached) &&
                    DateTime.UtcNow - cached.Item1 < TimeSpan.FromMinutes(5) &&
                    IsValidSizePair(cached.working, cached.total))
                {
                    return (cached.working, cached.total);
                }
            }

            if (!_sizeScanForced)
            {
                var current = GetCurrentSnapshotSafe();

                if (HasValidSizes(current) &&
                    string.Equals(
                        NormalizeCacheKey(current.WorkingDir),
                        cacheKey,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return (current.WorkingCopySize, current.RepoTotalSize);
                }
            }

            // FIX: przy zajetym SvnRunner zwracamy ostatnie znane
            // rozmiary zamiast "...". Manager nadpisuje snapshot tym,
            // co tu zwrocimy, wiec "..." kasowalo poprawne dane.
            if (SvnRunner.ActiveOperationsCount > 0)
            {
                TryGetKnownSizes(cacheKey, out var knownSizes);
                return knownSizes;
            }

            try
            {
                string wcRoot = GetWorkingCopyRootForMonitor(path);
                if (string.IsNullOrWhiteSpace(wcRoot))
                    wcRoot = path;

                var sizes = await GetSizesForNestedAsync(
                    path,
                    wcRoot,
                    token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (!IsValidSizePair(sizes.WorkingSize, sizes.TotalSize))
                {
                    TryGetKnownSizes(cacheKey, out var knownSizes);
                    return knownSizes;
                }

                lock (_sizeCacheLock)
                {
                    _sizeCache[cacheKey] = (
                        DateTime.UtcNow,
                        sizes.WorkingSize,
                        sizes.TotalSize);
                }

                _sizeScanForced = false;

                return sizes;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarningSafe($"[SVNBar] GetSizesWithCache failed: {ex.Message}");
                TryGetKnownSizes(cacheKey, out var knownSizes);
                return knownSizes;
            }
        }

        private bool TryGetKnownSizes(
            string cacheKey,
            out (string WorkingSize, string TotalSize) sizes)
        {
            lock (_sizeCacheLock)
            {
                if (_sizeCache.TryGetValue(cacheKey, out var cached) &&
                    IsValidSizePair(cached.working, cached.total))
                {
                    sizes = (cached.working, cached.total);
                    return true;
                }
            }

            var current = GetCurrentSnapshotSafe();

            if (HasValidSizes(current) &&
                string.Equals(
                    NormalizeCacheKey(current.WorkingDir),
                    cacheKey,
                    StringComparison.OrdinalIgnoreCase))
            {
                sizes = (current.WorkingCopySize, current.RepoTotalSize);
                return true;
            }

            sizes = ("...", "...");
            return false;
        }

        private static bool IsValidSizePair(string workingSize, string totalSize)
        {
            return !string.IsNullOrWhiteSpace(workingSize) &&
                   !string.IsNullOrWhiteSpace(totalSize) &&
                   workingSize != "..." &&
                   totalSize != "..." &&
                   workingSize != "Size unknown" &&
                   totalSize != "Size unknown";
        }

        private static string FormatSizeDisplay(string workingSize, string totalSize)
        {
            string local = FormatApproxSize(workingSize);
            string remote = FormatApproxSize(totalSize);
            return $"{local} / {remote}";
        }

        private static string FormatApproxSize(string value)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                string.Equals(value, "Size unknown", StringComparison.OrdinalIgnoreCase))
            {
                return "...";
            }

            string trimmed = value.Trim();
            return trimmed.StartsWith("~", StringComparison.Ordinal)
                ? trimmed
                : $"~{trimmed}";
        }

        private async Task<bool?> CheckCheckoutIncompleteAsync(
            string path,
            CancellationToken token = default)
        {
            try
            {
                string status = await SvnRunner.RunAsync(
                    "status",
                    path,
                    token: token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (status == null)
                    return null;

                if (status.IndexOf("svn: E", StringComparison.OrdinalIgnoreCase) >= 0)
                    return null;

                if (string.IsNullOrWhiteSpace(status))
                    return false;

                foreach (var rawLine in status.Split('\n'))
                {
                    string line = rawLine.TrimEnd('\r');
                    if (string.IsNullOrEmpty(line))
                        continue;

                    if (line[0] == '!')
                        return true;
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private async Task<bool?> CheckHasRemoteUpdatesAsync(
    string path,
    CancellationToken token = default)
        {
            try
            {
                string status = await SvnRunner.RunAsync(
                    "status -u --non-interactive",
                    path,
                    token: token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(status))
                    return false;

                if (status.IndexOf("svn: E", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    status.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return null;
                }

                foreach (var rawLine in status.Split('\n'))
                {
                    string line = rawLine.TrimEnd('\r');
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    if (line.StartsWith("Performing status on external item", StringComparison.Ordinal))
                        continue;

                    if (line.StartsWith("Status against revision", StringComparison.Ordinal))
                        continue;

                    // In 'svn status -u', column index 8 (9th char) indicates out-of-date status on server ('*').
                    if (line.Length > 8 && line[8] == '*')
                        return true;
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private string ExtractValue(string info, string key)
        {
            if (string.IsNullOrEmpty(info) || string.IsNullOrEmpty(key))
                return "unknown";

            string[] lines = info.Split('\n');
            foreach (string rawLine in lines)
            {
                string line = rawLine.TrimEnd('\r').TrimStart();
                if (line.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    string value = line.Substring(key.Length).Trim();
                    return string.IsNullOrWhiteSpace(value) ? "unknown" : value;
                }
            }

            return "unknown";
        }

        private string ExtractBranchName(string source)
        {
            if (string.IsNullOrWhiteSpace(source) || source == "unknown")
                return "unknown";

            string normalized = source.Replace("^/", "").Trim('/');
            if (string.IsNullOrEmpty(normalized))
                return "unknown";

            if (normalized.StartsWith("branches/", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("tags/", StringComparison.OrdinalIgnoreCase))
            {
                return normalized;
            }

            if (normalized.Equals("trunk", StringComparison.OrdinalIgnoreCase))
                return "trunk";

            int lastSlash = normalized.LastIndexOf('/');
            return lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
        }

        private string ExtractServerHost(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || url == "unknown")
                return "local";

            try
            {
                var uri = new Uri(url);
                if (!string.IsNullOrEmpty(uri.Host))
                    return uri.Host;
            }
            catch
            {
            }

            int schemeIdx = url.IndexOf("://", StringComparison.Ordinal);
            if (schemeIdx >= 0)
            {
                string rest = url.Substring(schemeIdx + 3);
                int slashIdx = rest.IndexOf('/');
                string authority = slashIdx >= 0 ? rest.Substring(0, slashIdx) : rest;
                int atIdx = authority.LastIndexOf('@');
                string hostPart = atIdx >= 0 ? authority.Substring(atIdx + 1) : authority;
                int colonIdx = hostPart.IndexOf(':');
                string host = colonIdx >= 0 ? hostPart.Substring(0, colonIdx) : hostPart;
                if (!string.IsNullOrWhiteSpace(host))
                    return host;
            }

            return "local";
        }

        private void StartSvnVersionRefreshInBackground(string workingDir)
        {
            // FIX: wersja z cache odswieza sie raz na 7 dni, nie co
            // sesje. Brak stempla przy istniejacej wersji oznacza
            // cache sprzed tej poprawki: stemplujemy i nie ruszamy.
            string cached = KnownBarValue(_svnVersionCached) ??
                KnownBarValue(_persistedSvnVersion);

            if (cached != null)
            {
                long stamp = Interlocked.Read(ref _persistedSvnVersionUnixSeconds);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                if (stamp <= 0)
                {
                    Interlocked.Exchange(ref _persistedSvnVersionUnixSeconds, now);
                    PersistSvnVersionSafe(cached);
                    return;
                }

                if (now - stamp < SvnVersionRefreshIntervalSeconds)
                    return;
            }

            lock (_svnVersionLock)
            {
                if (_svnVersionTask != null &&
                    !_svnVersionTask.IsFaulted &&
                    !_svnVersionTask.IsCanceled)
                {
                    return;
                }

                _svnVersionTask = Task.Run(() => RefreshSvnVersionAsync(workingDir));
            }
        }

        private async Task RefreshSvnVersionAsync(string workingDir)
        {
            try
            {
                // FIX: waitIdle=0 w logach, czyli odswiezenie startowalo,
                // zanim inne operacje zdazyly sie policzyc, i proces
                // svn --version (do 154 ms) konkurowal przy starcie
                // z info i statusem. Wersja z cache nie jest pilna,
                // wiec odswiezamy ja dopiero po ustabilizowaniu startu.
                int initialDelayMs = string.IsNullOrWhiteSpace(_svnVersionCached)
                    ? 2000
                    : 8000;

                await Task.Delay(initialDelayMs).ConfigureAwait(false);

                if (IsInactive())
                    return;

                var waitWatch = System.Diagnostics.Stopwatch.StartNew();

                while (!IsInactive() &&
                       SvnRunner.ActiveOperationsCount > 0 &&
                       waitWatch.ElapsedMilliseconds < SvnVersionRefreshMaxIdleWaitMs)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }

                waitWatch.Stop();

                if (IsInactive())
                    return;

                var loadWatch = System.Diagnostics.Stopwatch.StartNew();
                string version = await LoadSvnVersionAsync(workingDir).ConfigureAwait(false);
                loadWatch.Stop();

                if (IsInactive())
                    return;

                version = string.IsNullOrWhiteSpace(version) ? "?.?.?" : version.Trim();
                bool valid = version != "?.?.?";

                if (valid)
                {
                    _svnVersionCached = version;
                    PersistSvnVersionSafe(version);
                }
                else if (string.IsNullOrWhiteSpace(_svnVersionCached))
                {
                    _svnVersionCached = version;
                }

                LogWarningSafe(
                    $"[PERF] SVNBar SvnVersion refresh waitIdle={waitWatch.ElapsedMilliseconds} ms, " +
                    $"load={loadWatch.ElapsedMilliseconds} ms, version={version}");

                var current = GetCurrentSnapshotSafe();
                if (current == null)
                    return;

                bool changed;
                lock (_snapshotLock)
                {
                    changed = !string.Equals(
                        current.SvnVersion,
                        _svnVersionCached,
                        StringComparison.Ordinal);

                    if (changed)
                        current.SvnVersion = _svnVersionCached;
                }

                if (changed &&
                    _state == BarState.Idle &&
                    current.IsValid &&
                    IsSameCurrentSnapshot(current))
                {
                    SetContent(
                        BuildNormalContent(current, false),
                        "SvnVersionRefresh");
                }
            }
            catch
            {
                // Wersja to tylko napis w barze, blad nie moze nic psuc.
            }
        }

        private void PersistSvnVersionSafe(string version)
        {
            if (IsInactive() || string.IsNullOrWhiteSpace(version))
                return;

            PostToMainThread(() =>
            {
                if (IsInactive())
                    return;

                try
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                    PlayerPrefs.SetString(SvnVersionPrefsKey, version);
                    PlayerPrefs.SetString(SvnVersionPrefsTimeKey, now.ToString());
                    PlayerPrefs.Save();

                    _persistedSvnVersion = version;
                    Interlocked.Exchange(ref _persistedSvnVersionUnixSeconds, now);
                }
                catch
                {
                }
            });
        }

        private async Task<string> LoadSvnVersionAsync(string workingDir)
        {
            try
            {
                string result = await SvnRunner.RunAsync("--version --quiet", workingDir).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(result) ? "?.?.?" : result.Trim();
            }
            catch
            {
                return "?.?.?";
            }
        }

        private async Task<string> ResolveInfoPathAsync(
    string workingDir,
    CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                return workingDir;

            string cacheKey = NormalizeCacheKey(workingDir);

            lock (_infoPathCacheLock)
            {
                if (_infoPathCache.TryGetValue(cacheKey, out var entry) &&
                    (DateTime.UtcNow - entry.time).TotalSeconds < 60 &&
                    Directory.Exists(entry.infoPath))
                {
                    return entry.infoPath;
                }
            }

            var totalWatch = System.Diagnostics.Stopwatch.StartNew();
            long syncMs = -1;
            long loadMs = -1;
            long resolveMs = -1;
            long syncFallbackMs = -1;
            string result = null;
            string source = "workingDir";

            // FIX: zapisany anchor bierzemy synchronicznie. LoadFor +
            // GetOperationDir to czysty filesystem, bez procesu svn.
            // LoadForAsync walidowalo anchor dwoma svn info (root +
            // anchor, ~104 ms) przy kazdym starcie, a bar tylko
            // wyswietla dane. Operacje dalej waliduja przez
            // ResolveOperationDirAsync.
            var syncWatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                var syncPaths = SvnPathSettings.LoadFor(workingDir);
                if (syncPaths != null && !string.IsNullOrWhiteSpace(syncPaths.WcAnchorLocalPath))
                {
                    string syncOpDir = syncPaths.GetOperationDir(workingDir);
                    if (!string.IsNullOrWhiteSpace(syncOpDir) && Directory.Exists(syncOpDir))
                    {
                        result = syncOpDir;
                        source = "sync-anchor";
                    }
                }
            }
            catch (SvnPathException) { }
            catch { }

            syncMs = syncWatch.ElapsedMilliseconds;

            if (result == null)
            {
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();

                    SvnPathSettings paths = await SvnPathSettings
                        .LoadForAsync(workingDir, token)
                        .ConfigureAwait(false);

                    loadMs = watch.ElapsedMilliseconds;
                    watch.Restart();

                    string opDir = await paths
                        .ResolveOperationDirAsync(workingDir, token)
                        .ConfigureAwait(false);

                    resolveMs = watch.ElapsedMilliseconds;

                    if (!string.IsNullOrWhiteSpace(opDir) && Directory.Exists(opDir))
                    {
                        result = opDir;
                        source = "async";
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Fall through to sync anchor / WorkingDir below.
                }
            }

            if (result == null)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();

                try
                {
                    var paths = SvnPathSettings.LoadFor(workingDir);
                    if (paths != null && !string.IsNullOrWhiteSpace(paths.WcAnchorLocalPath))
                    {
                        string opDir = paths.GetOperationDir(workingDir);
                        if (!string.IsNullOrWhiteSpace(opDir) && Directory.Exists(opDir))
                        {
                            result = opDir;
                            source = "sync-fallback";
                        }
                    }
                }
                catch (SvnPathException) { }
                catch { }

                syncFallbackMs = watch.ElapsedMilliseconds;
            }

            result ??= workingDir;

            lock (_infoPathCacheLock)
            {
                _infoPathCache[cacheKey] = (DateTime.UtcNow, result);
            }

            SVNLogBridge.LogWarning(
                $"[PERF] SVNBar ResolveInfoPath total={totalWatch.ElapsedMilliseconds} ms, " +
                $"syncFirst={syncMs} ms, loadForAsync={loadMs} ms, " +
                $"resolveOperationDir={resolveMs} ms, syncFallback={syncFallbackMs} ms, " +
                $"source={source}, " +
                $"sameAsPath={string.Equals(result, workingDir, StringComparison.OrdinalIgnoreCase)}");

            return result;
        }

        public async Task<SVNProjectInfoSnapshot> BuildSnapshotAsync(
    SVNProject svnProject,
    string path,
    CancellationToken token = default,
    bool scheduleHeavyData = true,
    CancellationTokenSource ownerCts = null,
    bool useCachedInfo = false)
        {
            var snapshot = new SVNProjectInfoSnapshot();

            try
            {
                if (string.IsNullOrWhiteSpace(path) || IsInactive())
                    return snapshot;

                token.ThrowIfCancellationRequested();

                if (!SvnPathUtils.IsInsideWorkingCopy(path))
                    return snapshot;

                var totalWatch = System.Diagnostics.Stopwatch.StartNew();

                StartSvnVersionRefreshInBackground(path);

                var resolveWatch = System.Diagnostics.Stopwatch.StartNew();
                string infoPath = await ResolveInfoPathAsync(path, token).ConfigureAwait(false);
                resolveWatch.Stop();

                var sizeWatch = System.Diagnostics.Stopwatch.StartNew();

                string projectName =
                    svnProject != null &&
                    !string.IsNullOrEmpty(svnProject.projectName)
                        ? svnProject.projectName
                        : Path.GetFileName(
                            path.TrimEnd(
                                Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar));

                string cacheKey = NormalizeCacheKey(path);

                string cachedWorking = null;
                string cachedTotal = null;
                string sizesSource = "none";

                lock (_sizeCacheLock)
                {
                    DateTime now = DateTime.UtcNow;
                    long nowMs = BarClock.ElapsedMilliseconds;

                    if (nowMs - Interlocked.Read(ref _lastSizeCacheCleanupTick) > 10000)
                    {
                        Interlocked.Exchange(ref _lastSizeCacheCleanupTick, nowMs);

                        var expiredKeys = _sizeCache
                            .Where(kvp => (now - kvp.Value.time).TotalSeconds > SizeCacheTtlSeconds)
                            .Select(kvp => kvp.Key)
                            .ToList();

                        foreach (var key in expiredKeys)
                            _sizeCache.Remove(key);
                    }

                    if (_sizeCache.TryGetValue(cacheKey, out var entry) &&
                        (now - entry.time).TotalSeconds < SizeCacheTtlSeconds)
                    {
                        cachedWorking = entry.working;
                        cachedTotal = entry.total;
                        sizesSource = "mem-cache";
                    }
                }

                if (cachedWorking == null &&
                    svnProject != null &&
                    !string.IsNullOrWhiteSpace(svnProject.cachedWorkingSize))
                {
                    cachedWorking = svnProject.cachedWorkingSize;
                    cachedTotal = string.IsNullOrWhiteSpace(svnProject.cachedTotalSize)
                        ? "..."
                        : svnProject.cachedTotalSize;
                    sizesSource = "project-object";
                }

                if (cachedWorking == null)
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();

                        var projects = ProjectSettings.LoadProjects();
                        var persisted = projects?.FirstOrDefault(p =>
                            !string.IsNullOrEmpty(p.workingDir) &&
                            string.Equals(
                                NormalizeCacheKey(p.workingDir),
                                cacheKey,
                                StringComparison.OrdinalIgnoreCase));

                        if (persisted != null &&
                            !string.IsNullOrWhiteSpace(persisted.cachedWorkingSize))
                        {
                            cachedWorking = persisted.cachedWorkingSize;
                            cachedTotal = string.IsNullOrWhiteSpace(persisted.cachedTotalSize)
                                ? "..."
                                : persisted.cachedTotalSize;
                            sizesSource = "persisted-lookup";
                        }
                        else
                        {
                            sizesSource = persisted == null ? "no-project-entry" : "fields-empty";
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        sizesSource = "lookup-threw";
                    }
                }

                if (sizesSource != "mem-cache" &&
                    !string.IsNullOrWhiteSpace(cachedWorking) &&
                    cachedWorking != "..." &&
                    !string.IsNullOrWhiteSpace(cachedTotal) &&
                    cachedTotal != "...")
                {
                    lock (_sizeCacheLock)
                    {
                        _sizeCache[cacheKey] = (DateTime.UtcNow, cachedWorking, cachedTotal);
                    }
                }

                sizeWatch.Stop();

                token.ThrowIfCancellationRequested();

                // FIX: info snapshotu persystowane do pliku, jak rozmiary
                // i wersja SVN. Bar renderuje z cache, swieze svn info
                // idzie w tle i poprawia render. Wczesniej getInfo
                // (41-174 ms) blokowalo InitializeActiveProject.
                Dictionary<string, string> persistedInfo = useCachedInfo
                    ? ReadPersistedInfoCache(path)
                    : null;

                bool fromCache = persistedInfo != null;
                string rawInfo = null;
                long getInfoMs = 0;

                if (!fromCache)
                {
                    var infoWatch = System.Diagnostics.Stopwatch.StartNew();
                    rawInfo = await SvnRunner.GetInfoAsync(infoPath, token).ConfigureAwait(false);
                    infoWatch.Stop();
                    getInfoMs = infoWatch.ElapsedMilliseconds;
                }

                token.ThrowIfCancellationRequested();

                SVNLogBridge.LogWarning(
                    $"[PERF] SVNBar BuildSnapshot core={totalWatch.ElapsedMilliseconds} ms, " +
                    $"resolveInfo={resolveWatch.ElapsedMilliseconds} ms, " +
                    $"sizeLookup={sizeWatch.ElapsedMilliseconds} ms, " +
                    $"getInfo={getInfoMs} ms, " +
                    $"infoSource={(fromCache ? "persisted-cache" : "fresh")}, " +
                    $"versionWait=0 ms, " +
                    $"versionSource={(string.IsNullOrWhiteSpace(_svnVersionCached) ? "pending" : "cache")}, " +
                    $"sizesSource={sizesSource}, " +
                    $"infoPathSame={string.Equals(infoPath, path, StringComparison.OrdinalIgnoreCase)}");

                if (!fromCache &&
                    (string.IsNullOrWhiteSpace(rawInfo) || rawInfo == "unknown"))
                {
                    return snapshot;
                }

                snapshot.ProjectName = projectName;
                snapshot.WorkingDir = path;
                snapshot.WorkingCopySize = cachedWorking ?? "...";
                snapshot.RepoTotalSize = cachedTotal ?? "...";

                if (fromCache)
                {
                    ApplyPersistedInfo(snapshot, persistedInfo);
                }
                else
                {
                    ApplyRawInfo(snapshot, rawInfo);
                    WritePersistedInfoCache(path, snapshot);
                }

                snapshot.AppVersion = string.IsNullOrEmpty(_cachedAppVersion)
                    ? "unknown"
                    : _cachedAppVersion;
                snapshot.SvnVersion = string.IsNullOrWhiteSpace(_svnVersionCached)
                    ? "..."
                    : _svnVersionCached;
                snapshot.CurrentUser = svnManager?.CurrentUserName ?? "Unknown";

                string interruptReason = svnManager?.GetUpdateInterruptedReason(path);
                snapshot.UpdateInterrupted = !string.IsNullOrEmpty(interruptReason);
                snapshot.UpdateInterruptedReason = interruptReason;

                var previous = GetCurrentSnapshotSafe();
                bool sameWorkingCopy = false;

                if (previous != null)
                {
                    string previousPath = NormalizeCacheKey(previous.WorkingDir);
                    sameWorkingCopy =
                        !string.IsNullOrEmpty(previousPath) &&
                        string.Equals(previousPath, cacheKey, StringComparison.OrdinalIgnoreCase);

                    if (string.IsNullOrEmpty(previousPath))
                    {
                        sameWorkingCopy = string.Equals(
                            previous.ProjectName,
                            snapshot.ProjectName,
                            StringComparison.OrdinalIgnoreCase);
                    }
                }

                if (previous != null && previous.IsValid && sameWorkingCopy)
                {
                    snapshot.RemoteRevision = previous.RemoteRevision;
                    snapshot.IsOutdated = previous.IsOutdated;
                    snapshot.CheckoutIncomplete = previous.CheckoutIncomplete;
                }

                snapshot.IsValid = true;

                token.ThrowIfCancellationRequested();

                if (fromCache)
                {
                    _ = RefreshLocalInfoInBackgroundAsync(snapshot, path, infoPath, token);
                }

                if (scheduleHeavyData && !IsInactive())
                {
                    var activeCts = ownerCts ?? _snapshotCts;
                    if (activeCts != null && !activeCts.IsCancellationRequested)
                    {
                        _ = FillHeavySnapshotDataAsync(
                            snapshot,
                            path,
                            cacheKey,
                            activeCts.Token,
                            activeCts,
                            infoPath);
                    }
                }

                return snapshot;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVNBar] BuildSnapshotAsync failed: {ex.Message}");
                return snapshot;
            }
        }

        private void ApplyRawInfo(SVNProjectInfoSnapshot snapshot, string rawInfo)
        {
            snapshot.Revision = ExtractValue(rawInfo, "Revision:");
            snapshot.Author = ExtractValue(rawInfo, "Last Changed Author:");
            snapshot.Date = ExtractValue(rawInfo, "Last Changed Date:");
            snapshot.RelativeUrl = ExtractValue(rawInfo, "Relative URL:");
            snapshot.Url = ExtractValue(rawInfo, "URL:");
            snapshot.RepoRoot = ExtractValue(rawInfo, "Repository Root:");

            string source = snapshot.RelativeUrl != "unknown" ? snapshot.RelativeUrl : snapshot.Url;
            snapshot.Branch = ExtractBranchName(source);
            snapshot.Server = ExtractServerHost(snapshot.Url);
        }

        private void ApplyPersistedInfo(
            SVNProjectInfoSnapshot snapshot,
            Dictionary<string, string> info)
        {
            snapshot.Revision = GetCacheValue(info, "Revision");
            snapshot.Author = GetCacheValue(info, "Author");
            snapshot.Date = GetCacheValue(info, "Date");
            snapshot.RelativeUrl = GetCacheValue(info, "RelativeUrl");
            snapshot.Url = GetCacheValue(info, "Url");
            snapshot.RepoRoot = GetCacheValue(info, "RepoRoot");

            string source = snapshot.RelativeUrl != "unknown" ? snapshot.RelativeUrl : snapshot.Url;
            snapshot.Branch = ExtractBranchName(source);
            snapshot.Server = ExtractServerHost(snapshot.Url);
        }

        private static string GetCacheValue(Dictionary<string, string> info, string key)
        {
            return info != null &&
                   info.TryGetValue(key, out string value) &&
                   !string.IsNullOrWhiteSpace(value)
                ? value
                : "unknown";
        }

        private string GetPersistedInfoCachePath(string path)
        {
            if (string.IsNullOrWhiteSpace(_persistentDataPath) ||
                string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(
                    Encoding.UTF8.GetBytes(
                        NormalizeCacheKey(path).ToLowerInvariant()));

                string hex = BitConverter.ToString(hash)
                    .Replace("-", string.Empty)
                    .ToLowerInvariant();

                return Path.Combine(
                    _persistentDataPath,
                    "svnbar-info-" + hex + ".txt");
            }
        }

        private Dictionary<string, string> ReadPersistedInfoCache(string path)
        {
            try
            {
                string file = GetPersistedInfoCachePath(path);
                if (file == null || !File.Exists(file))
                    return null;

                var result = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (string line in File.ReadAllLines(file))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;

                    result[line.Substring(0, eq)] = line.Substring(eq + 1);
                }

                string revision = GetCacheValue(result, "Revision");
                if (revision == "unknown")
                    return null;

                if (GetCacheValue(result, "Url") == "unknown" &&
                    GetCacheValue(result, "RelativeUrl") == "unknown")
                {
                    return null;
                }

                return result;
            }
            catch
            {
                return null;
            }
        }

        private void WritePersistedInfoCache(string path, SVNProjectInfoSnapshot snapshot)
        {
            try
            {
                if (snapshot == null ||
                    string.IsNullOrWhiteSpace(snapshot.Revision) ||
                    snapshot.Revision == "unknown")
                {
                    return;
                }

                string file = GetPersistedInfoCachePath(path);
                if (file == null)
                    return;

                File.WriteAllLines(file, new[]
                {
            "Revision=" + (snapshot.Revision ?? string.Empty),
            "Author=" + (snapshot.Author ?? string.Empty),
            "Date=" + (snapshot.Date ?? string.Empty),
            "RelativeUrl=" + (snapshot.RelativeUrl ?? string.Empty),
            "Url=" + (snapshot.Url ?? string.Empty),
            "RepoRoot=" + (snapshot.RepoRoot ?? string.Empty)
        });
            }
            catch
            {
                // Cache to optymalizacja, blad zapisu nie moze nic psuc.
            }
        }

        private void InvalidatePersistedInfoCache(string path)
        {
            try
            {
                string file = GetPersistedInfoCachePath(path);
                if (file != null && File.Exists(file))
                    File.Delete(file);
            }
            catch
            {
            }
        }

        private async Task RefreshLocalInfoInBackgroundAsync(
    SVNProjectInfoSnapshot snapshot,
    string path,
    string infoPath,
    CancellationToken token)
        {
            try
            {
                // FIX: getInfo-bg startowalo od razu po snapshocie
                // z persisted-cache i na starcie bieglo rownolegle
                // ze statusem z InitializeActiveProject. Oba procesy
                // otwieraja te sama kopie robocza, wiec status placil
                // za kontencje o wc.db (dict=76 ms zamiast 50 ms).
                // Snapshot i tak renderuje sie z cache, wiec swieze
                // info moze poczekac na wolny SvnRunner, tak jak
                // FillHeavy i odswiezenie wersji SVN. Poczatkowy
                // delay daje statusowi czas na rejestracje
                // w ActiveOperationsCount.
                var waitWatch = System.Diagnostics.Stopwatch.StartNew();

                await Task.Delay(25, token).ConfigureAwait(false);

                while (!IsInactive() &&
                       SvnRunner.ActiveOperationsCount > 0 &&
                       waitWatch.ElapsedMilliseconds < 1500)
                {
                    await Task.Delay(10, token).ConfigureAwait(false);
                }

                waitWatch.Stop();

                if (IsInactive())
                    return;

                var watch = System.Diagnostics.Stopwatch.StartNew();
                string rawInfo = await SvnRunner.GetInfoAsync(infoPath, token).ConfigureAwait(false);
                watch.Stop();

                token.ThrowIfCancellationRequested();

                if (IsInactive())
                    return;

                LogWarningSafe(
                    $"[PERF] SVNBar getInfo-bg wait={waitWatch.ElapsedMilliseconds} ms, " +
                    $"fetch={watch.ElapsedMilliseconds} ms");

                if (string.IsNullOrWhiteSpace(rawInfo) || rawInfo == "unknown")
                {
                    lock (_snapshotLock)
                    {
                        snapshot.IsValid = false;
                    }

                    if (_state == BarState.Idle && IsSameCurrentSnapshot(snapshot))
                        ShowNoWorkingCopy(snapshot.ProjectName);

                    return;
                }

                bool changed;
                lock (_snapshotLock)
                {
                    string oldRevision = snapshot.Revision;
                    string oldBranch = snapshot.Branch;
                    string oldAuthor = snapshot.Author;
                    string oldDate = snapshot.Date;

                    ApplyRawInfo(snapshot, rawInfo);

                    changed =
                        oldRevision != snapshot.Revision ||
                        oldBranch != snapshot.Branch ||
                        oldAuthor != snapshot.Author ||
                        oldDate != snapshot.Date;
                }

                WritePersistedInfoCache(path, snapshot);

                if (changed &&
                    _state == BarState.Idle &&
                    snapshot.IsValid &&
                    IsSameCurrentSnapshot(snapshot))
                {
                    SetContent(
                        BuildNormalContent(snapshot, false),
                        "LocalInfoRefresh");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                // Odswiezenie w tle, snapshot z cache zostaje.
            }
        }

        public async Task FillHeavySnapshotDataAsync(
    SVNProjectInfoSnapshot snapshot,
    string path,
    string cacheKey,
    CancellationToken token,
    CancellationTokenSource requestCts,
    string infoPath = null)
        {
            if (snapshot == null ||
                string.IsNullOrWhiteSpace(path) ||
                IsInactive())
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(cacheKey))
                cacheKey = NormalizeCacheKey(path);

            try
            {
                bool hasHeavyCache = TryGetHeavyCacheV2(cacheKey, out var heavyCache);
                bool needHeavyScan = _heavyScanForced || !hasHeavyCache;
                bool needSizeScan = _sizeScanForced || !HasValidSizes(snapshot);

                if (!needHeavyScan && !needSizeScan)
                {
                    bool cacheChanged;

                    lock (_snapshotLock)
                    {
                        cacheChanged =
                            snapshot.RemoteRevision != heavyCache.remoteRevision ||
                            snapshot.IsOutdated != heavyCache.isOutdated ||
                            snapshot.CheckoutIncomplete != heavyCache.checkoutIncomplete;

                        snapshot.RemoteRevision = heavyCache.remoteRevision;
                        snapshot.IsOutdated = heavyCache.isOutdated;
                        snapshot.CheckoutIncomplete = heavyCache.checkoutIncomplete;
                    }

                    _checkoutIncomplete = heavyCache.checkoutIncomplete;

                    if (cacheChanged &&
                        ReferenceEquals(GetCurrentSnapshotSafe(), snapshot) &&
                        (_state == BarState.Idle || _state == BarState.PostUpdate))
                    {
                        SetContent(
                            BuildNormalContent(snapshot, false),
                            "FillHeavyCache");
                    }

                    return;
                }

                string resolvedInfoPath = path;

                if (needHeavyScan)
                {
                    resolvedInfoPath = !string.IsNullOrWhiteSpace(infoPath)
                        ? infoPath
                        : await ResolveInfoPathAsync(path, token).ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(resolvedInfoPath))
                        resolvedInfoPath = path;

                    const int waitTimeoutMs = 30000;
                    var waitWatch = System.Diagnostics.Stopwatch.StartNew();

                    while (SvnRunner.ActiveOperationsCount > 0)
                    {
                        token.ThrowIfCancellationRequested();

                        if (IsInactive() ||
                            _state == BarState.Updating ||
                            !IsCurrentSnapshotRequest(requestCts))
                        {
                            return;
                        }

                        if (waitWatch.ElapsedMilliseconds > waitTimeoutMs)
                            return;

                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                }

                token.ThrowIfCancellationRequested();

                if (IsInactive() ||
                    _state == BarState.Updating ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                Task<string> remoteTask = needHeavyScan
                    ? FillHeavyGetRemoteRevisionAsync(resolvedInfoPath, token)
                    : Task.FromResult(
                        hasHeavyCache ? heavyCache.remoteRevision : snapshot.RemoteRevision);

                Task<bool?> incompleteTask = needHeavyScan
                    ? FillHeavyCheckIncompleteAsync(resolvedInfoPath, token)
                    : Task.FromResult<bool?>(
                        hasHeavyCache ? heavyCache.checkoutIncomplete : snapshot.CheckoutIncomplete);

                Task<(string WorkingSize, string TotalSize)> sizeTask;

                if (needSizeScan)
                {
                    string wcRoot = GetWorkingCopyRootForMonitor(path);
                    if (string.IsNullOrWhiteSpace(wcRoot))
                        wcRoot = path;

                    sizeTask = GetSizesForNestedAsync(path, wcRoot, token);
                }
                else
                {
                    sizeTask = Task.FromResult<(string WorkingSize, string TotalSize)>(
                        (snapshot.WorkingCopySize, snapshot.RepoTotalSize));
                }

                string remoteRevision = await remoteTask.ConfigureAwait(false);
                bool? checkoutIncomplete = await incompleteTask.ConfigureAwait(false);

                long? localRevision = null;
                if (long.TryParse(snapshot.Revision, out long parsedLocal))
                    localRevision = parsedLocal;

                long? remoteRevisionNumber = null;
                if (long.TryParse(remoteRevision, out long parsedRemote))
                    remoteRevisionNumber = parsedRemote;

                bool? hasRemoteUpdates = null;

                if (needHeavyScan &&
                    (!remoteRevisionNumber.HasValue ||
                     !localRevision.HasValue ||
                     remoteRevisionNumber.Value <= localRevision.Value))
                {
                    hasRemoteUpdates = await FillHeavyCheckRemoteUpdatesAsync(
                        resolvedInfoPath,
                        token).ConfigureAwait(false);
                }

                var sizes = await sizeTask.ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (IsInactive() ||
                    _state == BarState.Updating ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                string effectiveRemoteRevision =
                    remoteRevision ??
                    (hasHeavyCache ? heavyCache.remoteRevision : snapshot.RemoteRevision);

                bool effectiveOutdated;

                if (remoteRevisionNumber.HasValue && localRevision.HasValue)
                {
                    effectiveOutdated =
                        remoteRevisionNumber.Value > localRevision.Value ||
                        hasRemoteUpdates == true;
                }
                else if (hasRemoteUpdates.HasValue)
                {
                    effectiveOutdated = hasRemoteUpdates.Value;
                }
                else
                {
                    effectiveOutdated =
                        hasHeavyCache ? heavyCache.isOutdated : snapshot.IsOutdated;
                }

                bool effectiveIncomplete =
                    checkoutIncomplete ??
                    (hasHeavyCache ? heavyCache.checkoutIncomplete : snapshot.CheckoutIncomplete);

                bool validSizes = IsValidSizePair(sizes.WorkingSize, sizes.TotalSize);

                bool heavyChanged;

                lock (_snapshotLock)
                {
                    heavyChanged =
                        snapshot.RemoteRevision != effectiveRemoteRevision ||
                        snapshot.IsOutdated != effectiveOutdated ||
                        snapshot.CheckoutIncomplete != effectiveIncomplete ||
                        (validSizes &&
                         (snapshot.WorkingCopySize != sizes.WorkingSize ||
                          snapshot.RepoTotalSize != sizes.TotalSize));

                    snapshot.RemoteRevision = effectiveRemoteRevision;
                    snapshot.IsOutdated = effectiveOutdated;
                    snapshot.CheckoutIncomplete = effectiveIncomplete;

                    if (validSizes)
                    {
                        snapshot.WorkingCopySize = sizes.WorkingSize;
                        snapshot.RepoTotalSize = sizes.TotalSize;
                    }
                }

                _checkoutIncomplete = effectiveIncomplete;

                if (needHeavyScan)
                {
                    StoreHeavyCacheV2(
                        cacheKey,
                        effectiveRemoteRevision,
                        effectiveOutdated,
                        effectiveIncomplete);

                    _heavyScanForced = false;
                }

                if (needSizeScan && validSizes)
                {
                    lock (_sizeCacheLock)
                    {
                        _sizeCache[cacheKey] = (
                            DateTime.UtcNow,
                            sizes.WorkingSize,
                            sizes.TotalSize);
                    }

                    _sizeScanForced = false;
                }

                if (heavyChanged &&
                    ReferenceEquals(GetCurrentSnapshotSafe(), snapshot) &&
                    (_state == BarState.Idle || _state == BarState.PostUpdate))
                {
                    SetContent(
                        BuildNormalContent(snapshot, false),
                        "FillHeavy");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsInactive() && !token.IsCancellationRequested)
                    LogWarningSafe($"[SVNBar] FillHeavy failed: {ex.Message}");
            }
        }

        private bool TryGetHeavyCacheV2(
            string cacheKey,
            out (string remoteRevision, bool isOutdated, bool checkoutIncomplete) entry)
        {
            lock (_heavyCacheV2Lock)
            {
                if (_heavyCacheV2.TryGetValue(cacheKey, out var cached))
                {
                    if (DateTime.UtcNow - cached.time <
                        TimeSpan.FromSeconds(HeavyCacheV2TtlSeconds))
                    {
                        entry = (
                            cached.remoteRevision,
                            cached.isOutdated,
                            cached.checkoutIncomplete);
                        return true;
                    }

                    _heavyCacheV2.Remove(cacheKey);
                }
            }

            entry = (null, false, false);
            return false;
        }

        private void StoreHeavyCacheV2(
            string cacheKey,
            string remoteRevision,
            bool isOutdated,
            bool checkoutIncomplete)
        {
            lock (_heavyCacheV2Lock)
            {
                _heavyCacheV2[cacheKey] = (
                    DateTime.UtcNow,
                    remoteRevision,
                    isOutdated,
                    checkoutIncomplete);
            }
        }

        private async Task<string> FillHeavyGetRemoteRevisionAsync(
    string infoPath,
    CancellationToken token)
        {
            try
            {
                string output = await SvnRunner.RunAsync(
                    "info -r HEAD --show-item revision",
                    infoPath,
                    false,
                    token).ConfigureAwait(false);

                string revision = output?.Trim();

                return long.TryParse(revision, out _)
                    ? revision
                    : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private async Task<bool?> FillHeavyCheckRemoteUpdatesAsync(
    string infoPath,
    CancellationToken token)
        {
            try
            {
                string output = await SvnRunner.RunAsync(
                    "status -u --non-interactive",
                    infoPath,
                    false,
                    token).ConfigureAwait(false);

                if (string.IsNullOrEmpty(output))
                    return null;

                foreach (string line in output.Split('\n'))
                {
                    if (line.StartsWith("Performing status on external item", StringComparison.Ordinal))
                        continue;

                    if (line.StartsWith("Status against revision", StringComparison.Ordinal))
                        continue;

                    if (line.Length > 8 && line[8] == '*')
                        return true;
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private async Task<bool?> FillHeavyCheckIncompleteAsync(
    string infoPath,
    CancellationToken token)
        {
            try
            {
                string output = await SvnRunner.RunAsync(
                    "status --non-interactive",
                    infoPath,
                    false,
                    token).ConfigureAwait(false);

                if (string.IsNullOrEmpty(output))
                    return null;

                foreach (string line in output.Split('\n'))
                {
                    if (line.Length > 0 && line[0] == '!')
                        return true;
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        public void BeginCheckout(
            string projectName,
            string workingDir)
        {
            if (IsInactive() || _state != BarState.Idle)
                return;

            _state = BarState.Updating;

            CancelSnapshotWork();

            EnsureSnapshotMetadataSafe(projectName, workingDir, replaceIfDifferent: true);

            var snapshot = GetCurrentSnapshotSafe();

            SetContent(
                BuildUpdatingContent(
                    projectName,
                    snapshot?.WorkingCopySize ?? "...",
                    snapshot?.RepoTotalSize ?? "..."),
                "BeginCheckout");

            StartSizeMonitor(workingDir);
        }

        public async Task EndCheckout(
    SVNProjectInfoSnapshot fallbackSnapshot)
        {
            await EndUpdate(fallbackSnapshot).ConfigureAwait(false);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _state = BarState.Idle;

            StopSizeMonitor();
            CancelSnapshotWork();
        }

        private static string NormalizeCacheKey(string path)
            => (path ?? string.Empty).Replace("\\", "/").TrimEnd('/');

        private void PersistProjectSizesSafe(string path, string workingSize, string totalSize)
        {
            if (IsInactive() || string.IsNullOrWhiteSpace(path))
                return;

            PostToMainThread(() =>
            {
                if (IsInactive())
                    return;

                try
                {
                    bool saved = ProjectSettings.UpdateProject(path, p =>
                    {
                        p.cachedWorkingSize = workingSize;
                        p.cachedTotalSize = totalSize;
                    });

                    if (!saved)
                    {
                        LogWarningSafe(
                            $"[SVNBar] Size cache was not saved. " +
                            $"Project not found for workingDir: '{path}'");
                    }
                }
                catch (Exception ex)
                {
                    LogWarningSafe(
                        $"[SVNBar] Failed to persist sizes for '{path}': {ex.Message}");
                }
            });
        }

        private static void LogWarningSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown)
                return;

            try { SVNLogBridge.LogWarning(message); }
            catch { }
        }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown)
                return;

            try { SVNLogBridge.LogWarning("[ERROR] " + message); }
            catch { }
        }

        public void InvalidateRemoteState()
        {
            if (IsInactive())
                return;

            ClearSizeCache();

            lock (_heavyCacheLock)
            {
                _heavyCache.Clear();
            }

            var current = GetCurrentSnapshotSafe();
            if (current != null)
            {
                lock (_snapshotLock)
                {
                    current.RemoteRevision = null;
                    current.IsOutdated = false;
                }

                // FIX: wczesniej reset _lastRenderedContent ustawial ten sam
                // string jeszcze raz. Teraz przebudowujemy tresc bez danych
                // zdalnych, a Tick ustawi ja tylko jesli sie zmienila.
                if (_state == BarState.Idle && current.IsValid)
                {
                    SetContent(
                        BuildNormalContent(current, false),
                        "InvalidateRemoteState");
                }
            }
        }

        public async Task RefreshNowAsync(bool forceRemoteCheck = true, bool isRefreshing = true)
        {
            if (IsInactive() || _state != BarState.Idle)
                return;

            string workingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                ShowNoWorkingCopy(svnManager?.CurrentProject?.projectName);
                return;
            }

            bool entered = false;
            try
            {
                await _refreshGate.WaitAsync().ConfigureAwait(false);
                entered = true;

                if (IsInactive() || _state != BarState.Idle)
                    return;

                if (forceRemoteCheck)
                {
                    ClearSizeCache();
                    _lastRemoteHeadCheckUtc = DateTime.UtcNow;
                }

                await ShowProjectInfo(
                    svnManager?.CurrentProject,
                    workingDir,
                    forceOutdatedCheck: forceRemoteCheck,
                    isRefreshing: isRefreshing).ConfigureAwait(false);
            }
            finally
            {
                if (entered)
                    _refreshGate.Release();
            }
        }

        public async Task NotifyWorkingCopySwitchedAsync(string newWorkingDir = null)
        {
            if (IsInactive())
                return;

            // Jesli bar utknal w stanie przejsciowym, odblokuj go.
            if (_state != BarState.Idle)
                _state = BarState.Idle;

            StopSizeMonitor();
            CancelSnapshotWork();

            ClearSizeCache();

            lock (_heavyCacheLock)
            {
                _heavyCache.Clear();
            }

            _checkoutIncomplete = false;

            // Anchor mogl sie zmienic — resetuj cache korzenia WC.
            lock (_wcRootCacheLock)
            {
                _wcRootCache = default;
            }

            lock (_infoPathCacheLock)
            {
                _infoPathCache.Clear();
            }

            // Wyczysc dane zdalne ze starego brancha (RemoteRevision/IsOutdated
            // dotyczyly poprzedniej galezi).
            var current = GetCurrentSnapshotSafe();
            if (current != null)
            {
                lock (_snapshotLock)
                {
                    current.RemoteRevision = null;
                    current.IsOutdated = false;
                    current.CheckoutIncomplete = false;
                }
            }

            // Wyczysc cache svn info w SvnRunner — inaczej pierwszy refresh
            // po switchu moze zwrocic stan sprzed przeleczenia.
            SvnRunner.InvalidateInfoCache(newWorkingDir);
            InvalidatePersistedInfoCache(newWorkingDir ?? svnManager?.WorkingDir);

            await RefreshNowAsync(forceRemoteCheck: true, isRefreshing: false)
                .ConfigureAwait(false);
        }

        public async Task NotifySingleFileUpdatedAsync(string filePath = null, bool forceRemoteCheck = true)
        {
            if (IsInactive() || _state != BarState.Idle)
                return;

            bool shouldCheckHead = forceRemoteCheck;
            if (shouldCheckHead)
            {
                double elapsed = (DateTime.UtcNow - _lastRemoteHeadCheckUtc).TotalSeconds;
                if (elapsed < SingleFileHeadCooldownSeconds)
                    shouldCheckHead = false;
            }

            if (shouldCheckHead)
            {
                InvalidateRemoteState();
            }

            if (!string.IsNullOrWhiteSpace(filePath))
                LogWarningSafe($"[SVNBar] Single file updated, refreshing bar: {filePath}");

            await RefreshNowAsync(forceRemoteCheck: shouldCheckHead, isRefreshing: true).ConfigureAwait(false);
        }
    }
}