using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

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

        private const int MonitorIntervalMs = 20000;
        private const int MonitorBusyDelayMs = 3000;
        private const int MonitorInitialDelayMs = 1200;

        // FIX: rozmiar to wartosc przyblizona (~), nie ma powodu skanowac
        // calego WC co 10 sekund ani przy kazdym otwarciu projektu.
        private const int SizeCacheTtlSeconds = 300;
        private const int HeavyCacheTtlSeconds = 60;

        private string _svnVersionCached = "";

        private Task<string> _svnVersionTask;
        private string _svnVersionCacheKey = "";
        private readonly object _svnVersionLock = new object();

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
            PrewarmStatusText();
        }

        private static void CaptureAppVersionOnMainThread()
        {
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

        // FIX: pierwszy kontakt z SVNColors, JIT SetLoadingContent i pierwsze
        // ustawienie tekstu TMP (rich text, glif ●, font atlas, layout)
        // kosztowaly 39 ms w klatce startowej. Tu robimy to w Awake,
        // przed pierwsza klatka, i przywracamy oryginalny tekst.
        private void PrewarmStatusText()
        {
            try
            {
                SetLoadingContent("Project");

                var text = svnUI?.StatusInfoText;
                if (text == null)
                    return;

                string original = text.text ?? string.Empty;

                string warm;
                lock (_renderLock)
                {
                    warm = _desiredContent;
                }

                text.text = warm;
                text.ForceMeshUpdate();

                text.text = original;
                text.ForceMeshUpdate();

                lock (_renderLock)
                {
                    _desiredContent = original;
                    _lastRenderedContent = original;
                }
            }
            catch
            {
                // Prewarm is best effort only.
            }
        }

        private bool IsInactive() => _disposed || SVNLogBridge.IsShuttingDown;

        private CancellationTokenSource ReplaceSnapshotCts()
        {
            var newCts = new CancellationTokenSource();

            var oldCts = Interlocked.Exchange(
                ref _snapshotCts,
                newCts);

            SVNShared.CancelAndDisposeLater(oldCts);

            return newCts;
        }

        private void CancelSnapshotWork()
        {
            var oldCts = Interlocked.Exchange(
                ref _snapshotCts,
                null);

            SVNShared.CancelAndDisposeLater(oldCts);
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

            if (IsInactive() || svnUI?.StatusInfoText == null)
                return;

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
                    // FIX: nie ustawiamy tekstu, jesli TMP juz go pokazuje.
                    // Kazde ustawienie to przebudowa layoutu canvasu.
                    if (!string.Equals(svnUI.StatusInfoText.text, content, StringComparison.Ordinal))
                        svnUI.StatusInfoText.text = content;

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
                    ownerCts: requestCts).ConfigureAwait(false);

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

            _state = BarState.Updating;

            CancelSnapshotWork();

            string workingDir = svnManager?.WorkingDir;
            EnsureSnapshotMetadataSafe(projectName, workingDir, replaceIfDifferent: true);

            var snapshot = GetCurrentSnapshotSafe();
            string size = snapshot?.WorkingCopySize ?? "...";
            string total = snapshot?.RepoTotalSize ?? "...";

            SetContent(
                BuildUpdatingContent(projectName, size, total),
                "BeginUpdate");

            StartSizeMonitor(workingDir);
        }

        public async Task EndUpdate(
            SVNProjectInfoSnapshot fallbackSnapshot)
        {
            if (IsInactive())
                return;

            _state = BarState.PostUpdate;

            StopSizeMonitor();
            CancelSnapshotWork();

            var postUpdateCts = ReplaceSnapshotCts();
            CancellationToken token = postUpdateCts.Token;

            ClearSizeCache();
            _checkoutIncomplete = false;

            var manager = svnManager;

            string workingDir =
                !string.IsNullOrWhiteSpace(fallbackSnapshot?.WorkingDir)
                    ? fallbackSnapshot.WorkingDir
                    : manager?.WorkingDir;

            string projectName =
                !string.IsNullOrWhiteSpace(fallbackSnapshot?.ProjectName)
                    ? fallbackSnapshot.ProjectName
                    : manager?.CurrentProject?.projectName ?? "Project";

            try
            {
                SVNProjectInfoSnapshot freshSnapshot = null;

                if (!string.IsNullOrWhiteSpace(workingDir))
                {
                    freshSnapshot = await BuildSnapshotAsync(
                        null,
                        workingDir,
                        token,
                        scheduleHeavyData: false,
                        ownerCts: postUpdateCts).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();

                if (IsInactive() || !IsCurrentSnapshotRequest(postUpdateCts))
                    return;

                SVNProjectInfoSnapshot snapshotToRender = null;

                if (freshSnapshot != null && freshSnapshot.IsValid)
                {
                    snapshotToRender = freshSnapshot;

                    if (!string.IsNullOrWhiteSpace(fallbackSnapshot?.ProjectName))
                        snapshotToRender.ProjectName = fallbackSnapshot.ProjectName;

                    snapshotToRender.WorkingDir = workingDir;
                    snapshotToRender.RemoteRevision = null;
                    snapshotToRender.IsOutdated = false;

                    string interruptReason =
                        manager?.GetUpdateInterruptedReason(workingDir);

                    snapshotToRender.UpdateInterrupted =
                        !string.IsNullOrEmpty(interruptReason);

                    snapshotToRender.UpdateInterruptedReason =
                        interruptReason;
                }
                else if (fallbackSnapshot != null)
                {
                    snapshotToRender = fallbackSnapshot;

                    if (string.IsNullOrWhiteSpace(snapshotToRender.WorkingDir))
                        snapshotToRender.WorkingDir = workingDir;

                    string fallbackPath = snapshotToRender.WorkingDir;

                    bool validWorkingCopy =
                        !string.IsNullOrWhiteSpace(fallbackPath) &&
                        Directory.Exists(fallbackPath) &&
                        SVNAssetLocator.IsWorkingCopy(fallbackPath);

                    snapshotToRender.IsValid = validWorkingCopy;

                    if (validWorkingCopy)
                    {
                        snapshotToRender.RemoteRevision = null;
                        snapshotToRender.IsOutdated = false;

                        string interruptReason =
                            manager?.GetUpdateInterruptedReason(fallbackPath);

                        snapshotToRender.UpdateInterrupted =
                            !string.IsNullOrEmpty(interruptReason);

                        snapshotToRender.UpdateInterruptedReason =
                            interruptReason;
                    }
                }

                token.ThrowIfCancellationRequested();

                if (snapshotToRender != null && snapshotToRender.IsValid)
                {
                    SetCurrentSnapshotSafe(snapshotToRender);

                    SetContent(
                        BuildNormalContent(snapshotToRender, false),
                        "EndUpdate");

                    string snapshotPath = snapshotToRender.WorkingDir;

                    if (!string.IsNullOrWhiteSpace(snapshotPath))
                    {
                        string cacheKey = NormalizeCacheKey(snapshotPath);

                        _ = FillHeavySnapshotDataAsync(
                            snapshotToRender,
                            snapshotPath,
                            cacheKey,
                            token,
                            postUpdateCts);
                    }
                }
                else
                {
                    ShowNoWorkingCopy(projectName);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVNBar] EndUpdate failed: {ex.Message}");

                if (!IsInactive() &&
                    !token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(postUpdateCts) &&
                    fallbackSnapshot != null)
                {
                    SetCurrentSnapshotSafe(fallbackSnapshot);

                    SetContent(
                        BuildNormalContent(fallbackSnapshot, false),
                        "EndUpdate-ExceptionFallback");
                }
            }
            finally
            {
                if (!token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(postUpdateCts) &&
                    _state == BarState.PostUpdate)
                {
                    _state = BarState.Idle;
                }
            }
        }

        public void EndUpdateFailed(SVNProjectInfoSnapshot oldSnapshot)
        {
            if (IsInactive())
                return;

            _state = BarState.PostUpdate;

            StopSizeMonitor();
            CancelSnapshotWork();

            ClearSizeCache();

            var refreshCts = ReplaceSnapshotCts();
            var manager = svnManager;

            string workingDir =
                !string.IsNullOrWhiteSpace(oldSnapshot?.WorkingDir)
                    ? oldSnapshot.WorkingDir
                    : manager?.WorkingDir;

            if (oldSnapshot != null)
            {
                if (string.IsNullOrWhiteSpace(oldSnapshot.WorkingDir))
                    oldSnapshot.WorkingDir = workingDir;

                SetCurrentSnapshotSafe(oldSnapshot);

                SetContent(
                    BuildNormalContent(oldSnapshot, false),
                    "EndUpdateFailed-OldSnapshot");
            }

            _ = RefreshAfterFailedUpdateAsync(
                oldSnapshot,
                workingDir,
                refreshCts);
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
            string svnVer = snapshot?.SvnVersion ?? "...";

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
            string svnVersion = snapshot.SvnVersion ?? "unknown";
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

            SVNShared.CancelAndDisposeLater(oldMonitorCts);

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

            SVNShared.CancelAndDisposeLater(oldMonitorCts);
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

                    if (SvnRunner.ActiveOperationsCount > 0 ||
                        Interlocked.Exchange(ref _monitorScanFlag, 1) == 1)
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

                        bool validSizes =
                            !string.IsNullOrWhiteSpace(sizes.WorkingSize) &&
                            !string.IsNullOrWhiteSpace(sizes.TotalSize) &&
                            sizes.WorkingSize != "Size unknown" &&
                            sizes.TotalSize != "Size unknown";

                        if (validSizes)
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
            if (string.IsNullOrWhiteSpace(path) || IsInactive())
                return ("...", "...");

            string cacheKey = NormalizeCacheKey(path);
            DateTime now = DateTime.UtcNow;

            lock (_sizeCacheLock)
            {
                if (_sizeCache.TryGetValue(cacheKey, out var entry) &&
                    (now - entry.time).TotalSeconds < SizeCacheTtlSeconds)
                {
                    return (entry.working, entry.total);
                }
            }

            token.ThrowIfCancellationRequested();

            // FIX: jesli snapshot ma zapisane rozmiary i nikt nie wymusil
            // skanu, nie skanujemy calego WC tylko po to, zeby potwierdzic
            // przyblizona wartosc.
            if (!_sizeScanForced)
            {
                var current = GetCurrentSnapshotSafe();
                if (HasValidSizes(current) &&
                    string.Equals(
                        NormalizeCacheKey(current.WorkingDir),
                        cacheKey,
                        StringComparison.OrdinalIgnoreCase))
                {
                    lock (_sizeCacheLock)
                    {
                        _sizeCache[cacheKey] = (
                            DateTime.UtcNow,
                            current.WorkingCopySize,
                            current.RepoTotalSize);
                    }

                    return (current.WorkingCopySize, current.RepoTotalSize);
                }
            }

            if (SvnRunner.ActiveOperationsCount > 0)
            {
                lock (_sizeCacheLock)
                {
                    if (_sizeCache.TryGetValue(cacheKey, out var cached))
                        return (cached.working, cached.total);
                }

                return ("...", "...");
            }

            string wcRoot = await GetWorkingCopyRootAsync(path, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var sizes = await GetSizesForNestedAsync(path, wcRoot, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            _sizeScanForced = false;

            bool validSizes =
                !string.IsNullOrWhiteSpace(sizes.WorkingSize) &&
                !string.IsNullOrWhiteSpace(sizes.TotalSize) &&
                sizes.WorkingSize != "Size unknown" &&
                sizes.TotalSize != "Size unknown";

            if (!validSizes || IsInactive())
                return sizes;

            lock (_sizeCacheLock)
            {
                _sizeCache[cacheKey] = (
                    DateTime.UtcNow,
                    sizes.WorkingSize,
                    sizes.TotalSize);
            }

            PersistProjectSizesSafe(path, sizes.WorkingSize, sizes.TotalSize);

            return sizes;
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

        private async Task EnsureVersionCached(
            string workingDir,
            CancellationToken token = default)
        {
            string cacheKey = NormalizeCacheKey(workingDir);
            Task<string> versionTask;

            lock (_svnVersionLock)
            {
                if (_svnVersionTask == null ||
                    _svnVersionTask.IsFaulted ||
                    !string.Equals(_svnVersionCacheKey, cacheKey, StringComparison.OrdinalIgnoreCase))
                {
                    _svnVersionCacheKey = cacheKey;
                    _svnVersionTask = LoadSvnVersionAsync(workingDir);
                }

                versionTask = _svnVersionTask;
            }

            string version = await versionTask.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            _svnVersionCached = string.IsNullOrWhiteSpace(version) ? "?.?.?" : version.Trim();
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

            try
            {
                SvnPathSettings paths = await SvnPathSettings
                    .LoadForAsync(workingDir, token)
                    .ConfigureAwait(false);

                string opDir = await paths
                    .ResolveOperationDirAsync(workingDir, token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(opDir) && Directory.Exists(opDir))
                    return opDir;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fall through to sync anchor / WorkingDir below.
            }

            try
            {
                var paths = SvnPathSettings.LoadFor(workingDir);
                if (paths != null && !string.IsNullOrWhiteSpace(paths.WcAnchorLocalPath))
                {
                    string opDir = paths.GetOperationDir(workingDir);
                    if (!string.IsNullOrWhiteSpace(opDir) && Directory.Exists(opDir))
                        return opDir;
                }
            }
            catch (SvnPathException) { }
            catch { }

            return workingDir;
        }

        public async Task<SVNProjectInfoSnapshot> BuildSnapshotAsync(
            SVNProject svnProject,
            string path,
            CancellationToken token = default,
            bool scheduleHeavyData = true,
            CancellationTokenSource ownerCts = null)
        {
            var snapshot = new SVNProjectInfoSnapshot();

            try
            {
                if (string.IsNullOrWhiteSpace(path) || IsInactive())
                    return snapshot;

                token.ThrowIfCancellationRequested();

                if (!SvnPathUtils.IsInsideWorkingCopy(path))
                    return snapshot;

                // Anchor przelaczany przez svn switch — tylko jego svn info
                // reprezentuje aktualny branch. Rozmiary i klucze cache zostaja
                // na oryginalnym path (tozsamosc projektu).
                string infoPath = await ResolveInfoPathAsync(path, token).ConfigureAwait(false);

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

                // FIX: zapisane rozmiary zasilaja cache pamieciowy, zeby
                // GetSizesWithCacheAsync managera nie skanowal WC od nowa.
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

                token.ThrowIfCancellationRequested();

                string rawInfo = await SvnRunner.GetInfoAsync(infoPath, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                await EnsureVersionCached(path, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(rawInfo) || rawInfo == "unknown")
                    return snapshot;

                snapshot.ProjectName = projectName;
                snapshot.WorkingDir = path;
                snapshot.WorkingCopySize = cachedWorking ?? "...";
                snapshot.RepoTotalSize = cachedTotal ?? "...";

                snapshot.Revision = ExtractValue(rawInfo, "Revision:");
                snapshot.Author = ExtractValue(rawInfo, "Last Changed Author:");
                snapshot.Date = ExtractValue(rawInfo, "Last Changed Date:");
                snapshot.RelativeUrl = ExtractValue(rawInfo, "Relative URL:");
                snapshot.Url = ExtractValue(rawInfo, "URL:");
                snapshot.RepoRoot = ExtractValue(rawInfo, "Repository Root:");

                string source = snapshot.RelativeUrl != "unknown" ? snapshot.RelativeUrl : snapshot.Url;
                snapshot.Branch = ExtractBranchName(source);
                snapshot.Server = ExtractServerHost(snapshot.Url);

                snapshot.AppVersion = string.IsNullOrEmpty(_cachedAppVersion)
    ? "unknown"
    : _cachedAppVersion;
                snapshot.SvnVersion = _svnVersionCached;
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

                // FIX: FillHeavy sam decyduje po cache, czy musi skanowac,
                // wiec nie blokujemy go juz swiezym cache rozmiarow.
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

        private async Task FillHeavySnapshotDataAsync(
    SVNProjectInfoSnapshot snapshot,
    string path,
    string cacheKey,
    CancellationToken token,
    CancellationTokenSource requestCts,
    string infoPath = null)
        {
            try
            {
                if (snapshot == null || string.IsNullOrWhiteSpace(path) || IsInactive())
                    return;

                token.ThrowIfCancellationRequested();

                if (requestCts != null && !IsCurrentSnapshotRequest(requestCts))
                    return;

                bool hasHeavyCache = TryGetHeavyCache(cacheKey, out var heavyCache);
                bool needHeavyScan = _heavyScanForced || !hasHeavyCache;
                bool needSizeScan = _sizeScanForced || !HasValidSizes(snapshot);

                // FIX: swiezy cache zdalny i zapisane rozmiary = zero skanow,
                // zero procesow svn. Wczesniej kazde ShowProjectInfo odpalalo
                // info -r HEAD, status -u, status i skan calego WC.
                if (!needHeavyScan && !needSizeScan)
                {
                    bool cachedChanged = false;

                    if (heavyCache.remoteRevision != null &&
                        snapshot.RemoteRevision != heavyCache.remoteRevision)
                    {
                        snapshot.RemoteRevision = heavyCache.remoteRevision;
                        cachedChanged = true;
                    }

                    if (snapshot.IsOutdated != heavyCache.outdated)
                    {
                        snapshot.IsOutdated = heavyCache.outdated;
                        cachedChanged = true;
                    }

                    if (heavyCache.incomplete.HasValue &&
                        snapshot.CheckoutIncomplete != heavyCache.incomplete.Value)
                    {
                        snapshot.CheckoutIncomplete = heavyCache.incomplete.Value;
                        _checkoutIncomplete = heavyCache.incomplete.Value;
                        cachedChanged = true;
                    }

                    string cachedInterruptReason = svnManager?.GetUpdateInterruptedReason(path);
                    bool cachedInterrupted = !string.IsNullOrEmpty(cachedInterruptReason);

                    if (snapshot.UpdateInterrupted != cachedInterrupted ||
                        snapshot.UpdateInterruptedReason != cachedInterruptReason)
                    {
                        snapshot.UpdateInterrupted = cachedInterrupted;
                        snapshot.UpdateInterruptedReason = cachedInterruptReason;
                        cachedChanged = true;
                    }

                    bool cachedCanRender = _state == BarState.Idle || _state == BarState.PostUpdate;

                    if (cachedChanged && cachedCanRender && IsSameCurrentSnapshot(snapshot))
                    {
                        SetContent(
                            BuildNormalContent(snapshot, false),
                            "FillHeavy-Cache");
                    }

                    return;
                }

                if (needHeavyScan)
                    infoPath = await ResolveInfoPathAsync(path, token).ConfigureAwait(false);

                while (SvnRunner.ActiveOperationsCount > 0)
                {
                    token.ThrowIfCancellationRequested();

                    if (IsInactive() || _state == BarState.Updating)
                        return;

                    await Task.Delay(500, token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();

                if (IsInactive() || _state == BarState.Updating)
                    return;

                // Zapytania zdalne i statusowe ida na anchor (infoPath) —
                // HEAD repo roota zafalszowalby wykrywanie "outdated".
                Task<string> remoteTask = needHeavyScan
                    ? SvnRunner.RunAsync(
                        "info -r HEAD --show-item revision",
                        infoPath,
                        token: token)
                    : Task.FromResult(heavyCache.remoteRevision);

                string wcRoot = needSizeScan
                    ? await GetWorkingCopyRootAsync(path, token).ConfigureAwait(false)
                    : path;
                token.ThrowIfCancellationRequested();

                Task<(string WorkingSize, string TotalSize)> sizeTask = needSizeScan
                    ? GetSizesForNestedAsync(path, wcRoot, token)
                    : Task.FromResult<(string WorkingSize, string TotalSize)>(
                        (snapshot.WorkingCopySize, snapshot.RepoTotalSize));

                Task<bool?> incompleteTask = needHeavyScan
                    ? CheckCheckoutIncompleteAsync(infoPath, token)
                    : Task.FromResult(heavyCache.incomplete);

                string remoteRevRaw = null;
                try { remoteRevRaw = await remoteTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { }

                string remoteRevision = null;
                if (!string.IsNullOrWhiteSpace(remoteRevRaw) &&
                    remoteRevRaw.IndexOf("Error", StringComparison.OrdinalIgnoreCase) < 0 &&
                    remoteRevRaw.IndexOf("svn: E", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    remoteRevision = remoteRevRaw.Trim();
                }

                bool parsedLocal = long.TryParse(snapshot.Revision, out long localRev);
                long remoteRev = 0;
                bool parsedRemote = !string.IsNullOrWhiteSpace(remoteRevision) &&
                                    long.TryParse(remoteRevision, out remoteRev);

                bool? hasRemoteUpdates = null;
                if (needHeavyScan && (!parsedLocal || !parsedRemote || remoteRev <= localRev))
                {
                    hasRemoteUpdates = await CheckHasRemoteUpdatesAsync(infoPath, token).ConfigureAwait(false);
                }

                (string WorkingSize, string TotalSize) sizes = ("Size unknown", "Size unknown");
                try { sizes = await sizeTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { }

                if (needSizeScan)
                    _sizeScanForced = false;

                bool? incomplete = null;
                try { incomplete = await incompleteTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { }

                token.ThrowIfCancellationRequested();

                if (IsInactive() || _state == BarState.Updating)
                    return;

                if (requestCts != null && !IsCurrentSnapshotRequest(requestCts))
                    return;

                bool changed = false;

                bool validSizes =
                    Directory.Exists(path) &&
                    !string.IsNullOrWhiteSpace(sizes.WorkingSize) &&
                    !string.IsNullOrWhiteSpace(sizes.TotalSize) &&
                    sizes.WorkingSize != "Size unknown" &&
                    sizes.TotalSize != "Size unknown";

                if (validSizes)
                {
                    bool sizeChanged =
                        snapshot.WorkingCopySize != sizes.WorkingSize ||
                        snapshot.RepoTotalSize != sizes.TotalSize;

                    snapshot.WorkingCopySize = sizes.WorkingSize;
                    snapshot.RepoTotalSize = sizes.TotalSize;

                    lock (_sizeCacheLock)
                    {
                        _sizeCache[cacheKey] = (
                            DateTime.UtcNow,
                            sizes.WorkingSize,
                            sizes.TotalSize);
                    }

                    if (needSizeScan)
                        PersistProjectSizesSafe(path, sizes.WorkingSize, sizes.TotalSize);

                    if (sizeChanged)
                        changed = true;
                }

                if (remoteRevision != null)
                {
                    if (snapshot.RemoteRevision != remoteRevision)
                        changed = true;

                    snapshot.RemoteRevision = remoteRevision;
                }

                bool newOutdated;
                if (!needHeavyScan)
                {
                    newOutdated = heavyCache.outdated;
                }
                else if (parsedLocal && parsedRemote)
                {
                    newOutdated = remoteRev > localRev || (hasRemoteUpdates == true && remoteRev >= localRev);
                }
                else if (hasRemoteUpdates.HasValue)
                {
                    newOutdated = hasRemoteUpdates.Value;
                }
                else
                {
                    newOutdated = false;
                }

                if (snapshot.IsOutdated != newOutdated)
                    changed = true;

                snapshot.IsOutdated = newOutdated;

                if (incomplete.HasValue)
                {
                    bool incompleteValue = incomplete.Value;
                    bool incompleteChanged = snapshot.CheckoutIncomplete != incompleteValue;

                    snapshot.CheckoutIncomplete = incompleteValue;
                    _checkoutIncomplete = incompleteValue;

                    if (incompleteChanged)
                        changed = true;
                }

                if (needHeavyScan)
                {
                    StoreHeavyCache(cacheKey, remoteRevision, newOutdated, incomplete);
                    _heavyScanForced = false;
                }

                string interruptReason = svnManager?.GetUpdateInterruptedReason(path);
                bool newInterrupted = !string.IsNullOrEmpty(interruptReason);
                bool interruptedChanged =
                    snapshot.UpdateInterrupted != newInterrupted ||
                    snapshot.UpdateInterruptedReason != interruptReason;

                snapshot.UpdateInterrupted = newInterrupted;
                snapshot.UpdateInterruptedReason = interruptReason;

                if (interruptedChanged)
                    changed = true;

                token.ThrowIfCancellationRequested();

                bool canRender = _state == BarState.Idle || _state == BarState.PostUpdate;

                if (changed && canRender && IsSameCurrentSnapshot(snapshot))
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
                LogWarningSafe($"[SVNBar] FillHeavySnapshotDataAsync failed: {ex.Message}");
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

            try { Debug.LogWarning(message); }
            catch { }
        }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown)
                return;

            try { Debug.LogError(message); }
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

        /// <summary>
        /// Wywolywac bezposrednio po udanym svn switch (branch lub tag), po tym jak
        /// switcher zaktualizuje swoj stan. Czysci wszystkie cache i wymusza
        /// natychmiastowe przeladowanie bara ze swiezego svn info na anchorze.
        /// </summary>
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