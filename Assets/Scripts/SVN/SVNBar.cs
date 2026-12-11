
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
        private string _svnVersionCached = "";
        private Task<string> _svnVersionTask;
        private readonly object _svnVersionLock = new object();

        private readonly Dictionary<string, (DateTime time, string working, string total)>
            _sizeCache = new();

        private readonly object _sizeCacheLock = new object();

        private long _lastSizeCacheCleanupTick;

        private (string path, string root) _wcRootCache;
        private readonly object _wcRootCacheLock = new object();

        private volatile bool _checkoutIncomplete;

        private CancellationTokenSource _snapshotCts;

        private volatile BarState _state = BarState.Idle;

        private volatile string _desiredContent = "";
        private volatile string _lastRenderedContent = "";

        private CancellationTokenSource _monitorCts;

        private int _monitorScanFlag;

        private volatile bool _disposed;

        public BarState CurrentState => _state;

        private const string BarColorNormal = "#4ca74c";
        private const string BarColorRefreshing = "#4FC3F7";
        private const string BarColorUpdating = "#FFD700";
        private const string BarColorInterrupted = "#FF8C00";
        private const string BarColorOutdated = "#FF5555";
        private const string BarColorBroken = "#000000";
        private const string BarColorProject = "#FFA500";

        public SVNBar(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
        }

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
            return ReferenceEquals(
                Interlocked.CompareExchange(
                    ref _snapshotCts,
                    null,
                    null),
                cts);
        }

        public void Tick()
        {
            if (_disposed || svnUI?.StatusInfoText == null)
                return;

            string content = _desiredContent;

            if (content != _lastRenderedContent)
            {
                svnUI.StatusInfoText.text = content;
                _lastRenderedContent = content;
            }
        }

        private void SetContent(string content, string source)
        {
            if (_disposed)
                return;

            if (_desiredContent != content)
                _desiredContent = content;
        }

        public void SetLoadingContent(string projectName)
        {
            string content =
                $"<size=150%><color={BarColorUpdating}>●</color></size> " +
                $"<color={BarColorProject}><b>{projectName}</b></color> | " +
                $"<color={BarColorUpdating}>Loading project...</color>";

            SetContent(content, "SetLoadingContent");
        }

        public void ShowNoWorkingCopy(string projectName = null)
        {
            string name = string.IsNullOrWhiteSpace(projectName)
                ? "Project"
                : projectName;

            string content =
                $"<size=150%><color={BarColorBroken}>●</color></size> " +
                $"<color={BarColorProject}><b>{name}</b></color> | " +
                $"<color={SVNColors.Dim}>No working copy / repo unavailable</color>";

            SetContent(content, "ShowNoWorkingCopy");
        }

        public async Task ShowProjectInfo(
            SVNProject svnProject,
            string path,
            bool forceOutdatedCheck = false,
            bool isRefreshing = false)
        {
            if (_disposed || _state != BarState.Idle)
                return;

            if (string.IsNullOrWhiteSpace(path))
            {
                ShowNoWorkingCopy(svnProject?.projectName);
                return;
            }

            string cacheKey = path
                .Replace("\\", "/")
                .TrimEnd('/');

            if (forceOutdatedCheck)
            {
                lock (_sizeCacheLock)
                {
                    _sizeCache.Remove(cacheKey);
                }
            }

            var requestCts = ReplaceSnapshotCts();
            CancellationToken token = requestCts.Token;

            try
            {
                if (_state != BarState.Idle ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                var snapshot = await BuildSnapshotAsync(
                    svnProject,
                    path,
                    token,
                    scheduleHeavyData: false);

                token.ThrowIfCancellationRequested();

                if (_state != BarState.Idle ||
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

                svnManager.CurrentSnapshot = snapshot;

                _lastRenderedContent = "";

                SetContent(
                    BuildNormalContent(snapshot, isRefreshing),
                    "ShowProjectInfo");

                _ = FillHeavySnapshotDataAsync(
                    snapshot,
                    path,
                    cacheKey,
                    token);
            }
            catch (OperationCanceledException)
            {
                
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested ||
                    !IsCurrentSnapshotRequest(requestCts))
                {
                    return;
                }

                Debug.LogError(
                    $"[SVNBar] ShowProjectInfo failed: {ex.Message}");

                ShowNoWorkingCopy(
                    svnProject?.projectName ?? Path.GetFileName(path));
            }
        }

        public void RenderSnapshot(
            SVNProjectInfoSnapshot snapshot,
            bool isRefreshing = false)
        {
            if (_disposed ||
                _state != BarState.Idle ||
                snapshot == null)
            {
                return;
            }

            var current = svnManager?.CurrentSnapshot;

            if (current != null &&
                !string.IsNullOrEmpty(current.RemoteRevision) &&
                string.IsNullOrEmpty(snapshot.RemoteRevision))
            {
                string currentPath = current.WorkingDir?
                    .Replace("\\", "/")
                    .TrimEnd('/');

                string incomingPath = snapshot.WorkingDir?
                    .Replace("\\", "/")
                    .TrimEnd('/');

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
            if (_disposed || _state != BarState.Idle)
                return;

            _state = BarState.Updating;

            CancelSnapshotWork();

            string workingDir = svnManager?.WorkingDir;

            var current = svnManager?.CurrentSnapshot;

            bool replaceSnapshot =
                current == null ||
                !string.Equals(
                    current.ProjectName,
                    projectName,
                    StringComparison.OrdinalIgnoreCase);

            if (!replaceSnapshot &&
                !string.IsNullOrWhiteSpace(current.WorkingDir) &&
                !string.IsNullOrWhiteSpace(workingDir))
            {
                replaceSnapshot = !string.Equals(
                    current.WorkingDir,
                    workingDir,
                    StringComparison.OrdinalIgnoreCase);
            }

            if (replaceSnapshot)
            {
                svnManager.CurrentSnapshot = new SVNProjectInfoSnapshot
                {
                    ProjectName = projectName,
                    WorkingDir = workingDir,
                    WorkingCopySize = "...",
                    RepoTotalSize = "...",
                    IsValid = true
                };
            }

            var snapshot = svnManager.CurrentSnapshot;

            if (snapshot != null)
            {
                if (string.IsNullOrWhiteSpace(snapshot.ProjectName))
                    snapshot.ProjectName = projectName;

                if (string.IsNullOrWhiteSpace(snapshot.WorkingDir))
                    snapshot.WorkingDir = workingDir;
            }

            string size = snapshot?.WorkingCopySize ?? "...";
            string total = snapshot?.RepoTotalSize ?? "...";

            SetContent(
                BuildUpdatingContent(projectName, size, total),
                "BeginUpdate");

            var newMonitorCts = new CancellationTokenSource();

            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                newMonitorCts);

            SVNShared.CancelAndDisposeLater(oldMonitorCts);

            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                _ = RunSizeMonitor(
                    workingDir,
                    newMonitorCts.Token);
            }
        }

        public async Task EndUpdate(
            SVNProjectInfoSnapshot fallbackSnapshot)
        {
            if (_disposed)
                return;

            _state = BarState.PostUpdate;

            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                null);

            SVNShared.CancelAndDisposeLater(oldMonitorCts);

            CancelSnapshotWork();

            var postUpdateCts = ReplaceSnapshotCts();
            CancellationToken token = postUpdateCts.Token;

            ClearSizeCache();
            _checkoutIncomplete = false;

            string workingDir =
                !string.IsNullOrWhiteSpace(fallbackSnapshot?.WorkingDir)
                    ? fallbackSnapshot.WorkingDir
                    : svnManager?.WorkingDir;

            string projectName =
                !string.IsNullOrWhiteSpace(fallbackSnapshot?.ProjectName)
                    ? fallbackSnapshot.ProjectName
                    : svnManager?.CurrentProject?.projectName ?? "Project";

            try
            {
                SVNProjectInfoSnapshot freshSnapshot = null;

                if (!string.IsNullOrWhiteSpace(workingDir))
                {
                    freshSnapshot = await BuildSnapshotAsync(
                        null,
                        workingDir,
                        token,
                        scheduleHeavyData: false);
                }

                token.ThrowIfCancellationRequested();

                if (!IsCurrentSnapshotRequest(postUpdateCts))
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
                        svnManager?.GetUpdateInterruptedReason(workingDir);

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
                            svnManager?.GetUpdateInterruptedReason(fallbackPath);

                        snapshotToRender.UpdateInterrupted =
                            !string.IsNullOrEmpty(interruptReason);

                        snapshotToRender.UpdateInterruptedReason =
                            interruptReason;
                    }
                }

                token.ThrowIfCancellationRequested();

                if (snapshotToRender != null && snapshotToRender.IsValid)
                {
                    svnManager.CurrentSnapshot = snapshotToRender;

                    _lastRenderedContent = "";

                    SetContent(
                        BuildNormalContent(snapshotToRender, false),
                        "EndUpdate");

                    string snapshotPath = snapshotToRender.WorkingDir;

                    if (!string.IsNullOrWhiteSpace(snapshotPath))
                    {
                        string cacheKey = snapshotPath
                            .Replace("\\", "/")
                            .TrimEnd('/');

                        _ = FillHeavySnapshotDataAsync(
                            snapshotToRender,
                            snapshotPath,
                            cacheKey,
                            token);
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
                Debug.LogError(
                    $"[SVNBar] EndUpdate failed: {ex.Message}");

                if (!token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(postUpdateCts) &&
                    fallbackSnapshot != null)
                {
                    svnManager.CurrentSnapshot = fallbackSnapshot;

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
            if (_disposed)
                return;

            _state = BarState.PostUpdate;

            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                null);

            SVNShared.CancelAndDisposeLater(oldMonitorCts);

            CancelSnapshotWork();

            ClearSizeCache();

            var refreshCts = ReplaceSnapshotCts();

            string workingDir =
                !string.IsNullOrWhiteSpace(oldSnapshot?.WorkingDir)
                    ? oldSnapshot.WorkingDir
                    : svnManager?.WorkingDir;

            if (oldSnapshot != null)
            {
                if (string.IsNullOrWhiteSpace(oldSnapshot.WorkingDir))
                    oldSnapshot.WorkingDir = workingDir;

                svnManager.CurrentSnapshot = oldSnapshot;

                _lastRenderedContent = "";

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
                        scheduleHeavyData: false);
                }

                token.ThrowIfCancellationRequested();

                if (!IsCurrentSnapshotRequest(refreshCts))
                    return;

                if (snapshot != null && snapshot.IsValid)
                {
                    snapshot.WorkingDir = workingDir;

                    if (!string.IsNullOrWhiteSpace(oldSnapshot?.ProjectName))
                        snapshot.ProjectName = oldSnapshot.ProjectName;

                    if (string.IsNullOrEmpty(snapshot.RemoteRevision) &&
                        !string.IsNullOrEmpty(oldSnapshot?.RemoteRevision))
                    {
                        snapshot.RemoteRevision =
                            oldSnapshot.RemoteRevision;

                        snapshot.IsOutdated =
                            oldSnapshot.IsOutdated;
                    }

                    if (oldSnapshot != null &&
                        oldSnapshot.UpdateInterrupted &&
                        !snapshot.UpdateInterrupted)
                    {
                        snapshot.UpdateInterrupted = true;

                        snapshot.UpdateInterruptedReason =
                            oldSnapshot.UpdateInterruptedReason;
                    }

                    svnManager.CurrentSnapshot = snapshot;

                    _lastRenderedContent = "";

                    SetContent(
                        BuildNormalContent(snapshot, false),
                        "EndUpdateFailed-Fresh");

                    string cacheKey = workingDir
                        .Replace("\\", "/")
                        .TrimEnd('/');

                    _ = FillHeavySnapshotDataAsync(
                        snapshot,
                        workingDir,
                        cacheKey,
                        token);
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

                    svnManager.CurrentSnapshot = oldSnapshot;

                    _lastRenderedContent = "";

                    if (validWorkingCopy)
                    {
                        SetContent(
                            BuildNormalContent(oldSnapshot, false),
                            "EndUpdateFailed-Fallback");

                        string cacheKey = fallbackPath
                            .Replace("\\", "/")
                            .TrimEnd('/');

                        _ = FillHeavySnapshotDataAsync(
                            oldSnapshot,
                            fallbackPath,
                            cacheKey,
                            token);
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
                Debug.LogWarning(
                    $"[SVNBar] Refresh after failed update failed: {ex.Message}");

                if (!token.IsCancellationRequested &&
                    IsCurrentSnapshotRequest(refreshCts) &&
                    oldSnapshot != null)
                {
                    svnManager.CurrentSnapshot = oldSnapshot;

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
            var snapshot = svnManager?.CurrentSnapshot;

            string user = snapshot?.CurrentUser ?? "...";
            string branch = snapshot?.Branch ?? "...";
            string rev = snapshot?.Revision ?? "...";
            string svnVer = snapshot?.SvnVersion ?? "...";

            projectName = string.IsNullOrWhiteSpace(projectName)
                ? "Project"
                : projectName;

            return
                $"<size=150%><color={BarColorUpdating}>●</color></size> " +
                $"<color={BarColorProject}><b>{projectName}</b> ({FormatSizeDisplay(workingSize, totalSize)})</color> | " +
                $"<color={SVNColors.Header}>User:</color> <color={SVNColors.Info}>{user}</color> | " +
                $"<color={SVNColors.Header}>Branch:</color> <color={SVNColors.Info}>{branch}</color> | " +
                $"<color={SVNColors.Header}>Rev:</color> <color={SVNColors.Info}>{rev}</color> | " +
                $"<color={SVNColors.Info}>SVN: {svnVer}</color>" +
                $" | <color={BarColorUpdating}>Updating...</color>";
        }

        private string BuildNormalContent(
            SVNProjectInfoSnapshot snapshot,
            bool isRefreshing)
        {
            if (snapshot == null)
            {
                return
                    $"<size=150%><color={BarColorBroken}>●</color></size> " +
                    $"<color={BarColorProject}><b>Project</b></color> | " +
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

            bool repoBroken =
                string.IsNullOrWhiteSpace(workingDir) ||
                !Directory.Exists(workingDir) ||
                !SVNAssetLocator.IsWorkingCopy(workingDir) ||
                !snapshot.IsValid ||
                revision == "unknown";

            if (repoBroken)
            {
                return
                    $"<size=150%><color={BarColorBroken}>●</color></size> " +
                    $"<color={BarColorProject}><b>{projectName}</b></color> | " +
                    $"<color={SVNColors.Dim}>No working copy / repo unavailable</color>";
            }

            string interruptReason =
                svnManager?.GetUpdateInterruptedReason(workingDir);

            bool interrupted =
                !string.IsNullOrEmpty(interruptReason) ||
                snapshot.UpdateInterrupted;

            string statusColor;

            if (isRefreshing)
                statusColor = BarColorRefreshing;
            else if (interrupted)
                statusColor = BarColorInterrupted;
            else if (snapshot.IsOutdated)
                statusColor = BarColorOutdated;
            else
                statusColor = BarColorNormal;

            string dateValue = snapshot.Date ?? "";

            string shortDate =
                !string.IsNullOrWhiteSpace(dateValue) &&
                dateValue != "unknown"
                    ? dateValue.Split('(')[0].Trim()
                    : "no dates";

            string headValue =
                !string.IsNullOrEmpty(snapshot.RemoteRevision) &&
                snapshot.RemoteRevision != "unknown"
                    ? snapshot.RemoteRevision
                    : null;

            string displayRevision = revision;

            if (interrupted)
            {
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
                    $"<color={BarColorInterrupted}><b>{displayRevision}</b>{headPart}</color>";
            }
            else if (snapshot.IsOutdated)
            {
                revDisplay =
                    $"<color={BarColorOutdated}><b>{revision}</b> (HEAD: {headValue ?? "unknown"})</color>";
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

            return
                $"<size=150%><color={statusColor}>●</color></size> " +
                $"<color={BarColorProject}><b>{projectName}</b> ({FormatSizeDisplay(snapshot.WorkingCopySize, snapshot.RepoTotalSize)})</color> | " +
                $"<color={SVNColors.Header}>User:</color> <color={SVNColors.Info}>{currentUser}</color> | " +
                $"<color={SVNColors.Header}>Branch:</color> <color={SVNColors.Info}>{branch}</color> | " +
                $"<color={SVNColors.Header}>Rev:</color> <color={SVNColors.Info}>{revDisplay}</color> | " +
                $"<color={SVNColors.Header}>By:</color> <color={SVNColors.Info}>{author}</color> | " +
                $"<color={SVNColors.Info}>{shortDate}</color> | " +
                $"<color={SVNColors.Info}>Srv: {server}</color> | " +
                $"<color={SVNColors.Info}>App: {appVersion}</color> | " +
                $"<color={SVNColors.Info}>SVN: {svnVersion}</color>";
        }

        public void ClearSizeCache()
        {
            lock (_sizeCacheLock)
            {
                _sizeCache.Clear();
            }
        }

        public async Task<(string WorkingSize, string TotalSize)> GetFolderSizesAsync(
            string path,
            CancellationToken token = default)
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(path))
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

                            if (fi.FullName.IndexOf(
                                    ".svn",
                                    StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                isSvn = SvnPathUtils.IsInsideSvnAdminDir(fi.FullName);
                            }

                            if (!isSvn)
                                workingBytes += length;
                        }
                        catch
                        {
                           
                        }

                        if ((++fileCount & 0x1F) == 0)
                            token.ThrowIfCancellationRequested();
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
            }, token);
        }

        public async Task<string> GetFolderSizeAsync(
            string path,
            CancellationToken token = default,
            bool includeSvnTemp = false)
        {
            var sizes = await GetFolderSizesAsync(path, token);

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
                    string.Equals(
                        _wcRootCache.path,
                        path,
                        StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(_wcRootCache.root) &&
                    Directory.Exists(_wcRootCache.root))
                {
                    return _wcRootCache.root;
                }
            }

            string root = null;

            try
            {
                root = SvnPathUtils.FindWorkingCopyRoot(path);
            }
            catch
            {
                
            }

            if (!string.IsNullOrWhiteSpace(root) &&
                Directory.Exists(root))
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
                    string.Equals(
                        _wcRootCache.path,
                        path,
                        StringComparison.OrdinalIgnoreCase) &&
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
                    token: token);

                token.ThrowIfCancellationRequested();

                if (!string.IsNullOrWhiteSpace(raw) &&
                    raw.IndexOf(
                        "Error",
                        StringComparison.OrdinalIgnoreCase) < 0 &&
                    raw.IndexOf(
                        "svn: E",
                        StringComparison.OrdinalIgnoreCase) < 0)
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
                    string localRoot =
                        SvnPathUtils.FindWorkingCopyRoot(path);

                    if (!string.IsNullOrWhiteSpace(localRoot) &&
                        Directory.Exists(localRoot))
                    {
                        root = localRoot;
                    }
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
                string.Equals(
                    projectPath,
                    wcRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                return await GetFolderSizesAsync(projectPath, token);
            }

            string projectNorm = projectPath
                .Replace("\\", "/")
                .TrimEnd('/');

            string wcNorm = wcRoot
                .Replace("\\", "/")
                .TrimEnd('/');

            bool isNested = projectNorm.StartsWith(
                wcNorm + "/",
                StringComparison.OrdinalIgnoreCase);

            if (isNested)
            {
                return await Task.Run(
                    () => ComputeNestedSizes(wcRoot, projectPath, token),
                    token);
            }

            var workingOnly = await GetFolderSizesAsync(
                projectPath,
                token);

            token.ThrowIfCancellationRequested();

            var totalOnly = await GetFolderSizesAsync(
                wcRoot,
                token);

            return (
                workingOnly.WorkingSize,
                totalOnly.TotalSize);
        }

        private (string WorkingSize, string TotalSize) ComputeNestedSizes(
            string wcRoot,
            string projectPath,
            CancellationToken token)
        {
            try
            {
                if (!Directory.Exists(wcRoot) ||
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

                string projectPrefix =
                    projectNative + Path.DirectorySeparatorChar;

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
                            string.Equals(
                                full,
                                projectNative,
                                StringComparison.OrdinalIgnoreCase) ||
                            full.StartsWith(
                                projectPrefix,
                                StringComparison.OrdinalIgnoreCase);

                        if (underProject)
                        {
                            bool isSvn = false;

                            if (full.IndexOf(
                                    ".svn",
                                    StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                isSvn = SvnPathUtils.IsInsideSvnAdminDir(full);
                            }

                            if (!isSvn)
                                workingBytes += length;
                        }
                    }
                    catch
                    {
                    }

                    if ((++fileCount & 0x1F) == 0)
                        token.ThrowIfCancellationRequested();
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

        private async Task RunSizeMonitor(
            string path,
            CancellationToken token)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    return;

                await Task.Delay(400, token);

                string wcRoot = GetWorkingCopyRootForMonitor(path);

                string cacheKey = path
                    .Replace("\\", "/")
                    .TrimEnd('/');

                while (!token.IsCancellationRequested &&
                       _state == BarState.Updating)
                {
                    if (!Directory.Exists(path))
                    {
                        await Task.Delay(3000, token);
                        continue;
                    }

                    if (Interlocked.Exchange(ref _monitorScanFlag, 1) == 1)
                    {
                        await Task.Delay(1000, token);
                        continue;
                    }

                    try
                    {
                        var sizes = await GetSizesForNestedAsync(
                            path,
                            wcRoot,
                            token);

                        token.ThrowIfCancellationRequested();

                        if (_state != BarState.Updating)
                            break;

                        bool validSizes =
                            !string.IsNullOrWhiteSpace(sizes.WorkingSize) &&
                            !string.IsNullOrWhiteSpace(sizes.TotalSize) &&
                            sizes.WorkingSize != "Size unknown" &&
                            sizes.TotalSize != "Size unknown";

                        if (validSizes)
                        {
                            var snapshot = svnManager?.CurrentSnapshot;

                            if (snapshot != null && snapshot.IsValid)
                            {
                                string snapshotPath = snapshot.WorkingDir?
                                    .Replace("\\", "/")
                                    .TrimEnd('/');

                                bool sameWorkingCopy =
                                    string.IsNullOrEmpty(snapshotPath) ||
                                    string.Equals(
                                        snapshotPath,
                                        cacheKey,
                                        StringComparison.OrdinalIgnoreCase);

                                if (sameWorkingCopy)
                                {
                                    bool changed =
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

                                    if (changed)
                                    {
                                        SetContent(
                                            BuildUpdatingContent(
                                                snapshot.ProjectName,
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
                        Debug.LogWarning(
                            $"[SVNBar] Size monitor scan failed: {ex.Message}");
                    }
                    finally
                    {
                        Interlocked.Exchange(
                            ref _monitorScanFlag,
                            0);
                    }

                    await Task.Delay(3000, token);
                }
            }
            catch (OperationCanceledException)
            {

            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"[SVNBar] Size monitor stopped: {ex.Message}");
            }
        }

        public async Task<(string WorkingSize, string TotalSize)> GetSizesWithCacheAsync(
    string path,
    CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(path))
                return ("...", "...");

            string cacheKey = path
                .Replace("\\", "/")
                .TrimEnd('/');

            lock (_sizeCacheLock)
            {
                if (_sizeCache.TryGetValue(cacheKey, out var entry) &&
                    (DateTime.UtcNow - entry.time).TotalSeconds < 10)
                {
                    return (entry.working, entry.total);
                }
            }

            token.ThrowIfCancellationRequested();

            if (SvnRunner.ActiveOperationsCount > 0)
            {
                lock (_sizeCacheLock)
                {
                    if (_sizeCache.TryGetValue(cacheKey, out var cached))
                        return (cached.working, cached.total);
                }

                return ("...", "...");
            }

            string wcRoot = await GetWorkingCopyRootAsync(
                path,
                token);

            token.ThrowIfCancellationRequested();

            var sizes = await GetSizesForNestedAsync(
                path,
                wcRoot,
                token);

            token.ThrowIfCancellationRequested();

            bool validSizes =
                !string.IsNullOrWhiteSpace(sizes.WorkingSize) &&
                !string.IsNullOrWhiteSpace(sizes.TotalSize) &&
                sizes.WorkingSize != "Size unknown" &&
                sizes.TotalSize != "Size unknown";

            if (!validSizes)
                return sizes;

            lock (_sizeCacheLock)
            {
                _sizeCache[cacheKey] = (
                    DateTime.UtcNow,
                    sizes.WorkingSize,
                    sizes.TotalSize);
            }

            try
            {
                bool saved = ProjectSettings.UpdateProject(path, p =>
                {
                    p.cachedWorkingSize = sizes.WorkingSize;
                    p.cachedTotalSize = sizes.TotalSize;
                });

                if (!saved)
                {
                    Debug.LogWarning(
                        $"[SVNBar] Size cache was not saved. " +
                        $"Project not found for workingDir: '{path}'");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"[SVNBar] Failed to save project size cache for '{path}': {ex.Message}");
            }

            return sizes;
        }

        private static string FormatSizeDisplay(
            string workingSize,
            string totalSize)
        {
            string working =
                string.IsNullOrWhiteSpace(workingSize) ||
                workingSize == "Size unknown"
                    ? "..."
                    : workingSize;

            string workingDisplay =
                working == "..."
                    ? working
                    : "~" + working;

            if (string.IsNullOrWhiteSpace(totalSize) ||
                totalSize == "unknown" ||
                totalSize == "Size unknown")
            {
                return
                    $"<color={SVNColors.Header}>Project:</color> {workingDisplay}";
            }

            string totalDisplay =
                totalSize == "..."
                    ? totalSize
                    : "~" + totalSize;

            return
                $"<color={SVNColors.Header}>Project:</color> {workingDisplay} " +
                $"/ <color={SVNColors.Header}>Repo:</color> {totalDisplay}";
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
                    token: token);

                token.ThrowIfCancellationRequested();

                if (status == null)
                    return null;

                if (status.IndexOf(
                    "svn: E",
                    StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return null;
                }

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

        private string ExtractValue(string info, string key)
        {
            if (string.IsNullOrEmpty(info))
                return "unknown";

            int keyIndex = info.IndexOf(
                key,
                StringComparison.OrdinalIgnoreCase);

            if (keyIndex == -1)
                return "unknown";

            int valueStart = keyIndex + key.Length;

            while (valueStart < info.Length &&
                   char.IsWhiteSpace(info[valueStart]))
            {
                valueStart++;
            }

            int valueEnd = info.IndexOf('\n', valueStart);

            if (valueEnd == -1)
                valueEnd = info.Length;

            string value = info
                .Substring(valueStart, valueEnd - valueStart)
                .Trim();

            return string.IsNullOrWhiteSpace(value)
                ? "unknown"
                : value;
        }

        private async Task EnsureVersionCached(
            string workingDir,
            CancellationToken token = default)
        {
            Task<string> versionTask;

            lock (_svnVersionLock)
            {
                if (_svnVersionTask == null)
                {
                    _svnVersionTask = LoadSvnVersionAsync(workingDir);
                }

                versionTask = _svnVersionTask;
            }

            string version = await versionTask;

            token.ThrowIfCancellationRequested();

            _svnVersionCached =
                string.IsNullOrWhiteSpace(version)
                    ? "?.?.?"
                    : version.Trim();
        }

        private async Task<string> LoadSvnVersionAsync(string workingDir)
        {
            try
            {
                string result = await SvnRunner.RunAsync(
                    "--version --quiet",
                    workingDir);

                return string.IsNullOrWhiteSpace(result)
                    ? "?.?.?"
                    : result.Trim();
            }
            catch
            {
                return "?.?.?";
            }
        }

        public async Task<SVNProjectInfoSnapshot> BuildSnapshotAsync(
            SVNProject svnProject,
            string path,
            CancellationToken token = default,
            bool scheduleHeavyData = true)
        {
            var snapshot = new SVNProjectInfoSnapshot();

            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    return snapshot;

                token.ThrowIfCancellationRequested();

                if (!SvnPathUtils.IsInsideWorkingCopy(path))
                    return snapshot;

                string projectName =
                    svnProject != null &&
                    !string.IsNullOrEmpty(svnProject.projectName)
                        ? svnProject.projectName
                        : Path.GetFileName(
                            path.TrimEnd(
                                Path.DirectorySeparatorChar,
                                Path.AltDirectorySeparatorChar));

                string cacheKey = path
                    .Replace("\\", "/")
                    .TrimEnd('/');

                string cachedWorking = null;
                string cachedTotal = null;

                string sizesSource = "none";

                lock (_sizeCacheLock)
                {
                    long nowTick =
                        DateTime.UtcNow.Ticks /
                        TimeSpan.TicksPerMillisecond;

                    if (nowTick -
                        Interlocked.Read(ref _lastSizeCacheCleanupTick) > 10000)
                    {
                        Interlocked.Exchange(
                            ref _lastSizeCacheCleanupTick,
                            nowTick);

                        var now = DateTime.UtcNow;

                        var expiredKeys = _sizeCache
                            .Where(kvp =>
                                (now - kvp.Value.time).TotalSeconds > 10)
                            .Select(kvp => kvp.Key)
                            .ToList();

                        foreach (var key in expiredKeys)
                            _sizeCache.Remove(key);
                    }

                    var now2 = DateTime.UtcNow;

                    if (_sizeCache.TryGetValue(cacheKey, out var entry) &&
                        (now2 - entry.time).TotalSeconds < 10)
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

                    cachedTotal =
                        string.IsNullOrWhiteSpace(svnProject.cachedTotalSize)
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
                                p.workingDir.Replace("\\", "/").TrimEnd('/'),
                                cacheKey,
                                StringComparison.OrdinalIgnoreCase));

                        if (persisted != null &&
                            !string.IsNullOrWhiteSpace(persisted.cachedWorkingSize))
                        {
                            cachedWorking = persisted.cachedWorkingSize;

                            cachedTotal =
                                string.IsNullOrWhiteSpace(persisted.cachedTotalSize)
                                    ? "..."
                                    : persisted.cachedTotalSize;

                            sizesSource = "persisted-lookup";
                        }
                        else
                        {
                            sizesSource =
                                persisted == null
                                    ? "no-project-entry"
                                    : "fields-empty";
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

                Debug.Log(
                    $"[SVNBar] Sizes: source={sizesSource}, key='{cacheKey}', " +
                    $"working='{cachedWorking ?? "null"}', " +
                    $"total='{cachedTotal ?? "null"}'");

                bool fromMemCache = sizesSource == "mem-cache";

                token.ThrowIfCancellationRequested();

                string rawInfo = await SvnRunner.GetInfoAsync(
                    path,
                    token);

                token.ThrowIfCancellationRequested();

                await EnsureVersionCached(path, token);

                if (string.IsNullOrWhiteSpace(rawInfo) ||
                    rawInfo == "unknown")
                {
                    return snapshot;
                }

                snapshot.ProjectName = projectName;
                snapshot.WorkingDir = path;

                snapshot.WorkingCopySize = cachedWorking ?? "...";
                snapshot.RepoTotalSize = cachedTotal ?? "...";

                snapshot.Revision =
                    ExtractValue(rawInfo, "Revision:");

                snapshot.Author =
                    ExtractValue(rawInfo, "Last Changed Author:");

                snapshot.Date =
                    ExtractValue(rawInfo, "Last Changed Date:");

                snapshot.RelativeUrl =
                    ExtractValue(rawInfo, "Relative URL:");

                snapshot.Url =
                    ExtractValue(rawInfo, "URL:");

                snapshot.RepoRoot =
                    ExtractValue(rawInfo, "Repository Root:");

                string source =
                    snapshot.RelativeUrl != "unknown"
                        ? snapshot.RelativeUrl
                        : snapshot.Url;

                snapshot.Branch = "trunk";

                if (!string.IsNullOrEmpty(source) &&
                    source != "unknown")
                {
                    string branch = source
                        .Replace("^/", "")
                        .Trim();

                    if (branch.Contains("/"))
                        branch = Path.GetFileName(branch.TrimEnd('/'));

                    if (!string.IsNullOrEmpty(branch))
                        snapshot.Branch = branch;
                }

                snapshot.Server = "local";

                if (!string.IsNullOrEmpty(snapshot.Url) &&
                    snapshot.Url != "unknown")
                {
                    try
                    {
                        snapshot.Server = new Uri(snapshot.Url).Host;
                    }
                    catch
                    {
                    }
                }

                snapshot.AppVersion = Application.version;
                snapshot.SvnVersion = _svnVersionCached;

                snapshot.CurrentUser =
                    svnManager?.CurrentUserName ?? "Unknown";

                string interruptReason =
                    svnManager?.GetUpdateInterruptedReason(path);

                snapshot.UpdateInterrupted =
                    !string.IsNullOrEmpty(interruptReason);

                snapshot.UpdateInterruptedReason = interruptReason;

                var previous = svnManager?.CurrentSnapshot;

                bool sameWorkingCopy = false;

                if (previous != null)
                {
                    string previousPath = previous.WorkingDir?
                        .Replace("\\", "/")
                        .TrimEnd('/');

                    sameWorkingCopy =
                        !string.IsNullOrEmpty(previousPath) &&
                        string.Equals(
                            previousPath,
                            cacheKey,
                            StringComparison.OrdinalIgnoreCase);

                    if (string.IsNullOrEmpty(previousPath))
                    {
                        sameWorkingCopy = string.Equals(
                            previous.ProjectName,
                            snapshot.ProjectName,
                            StringComparison.OrdinalIgnoreCase);
                    }
                }

                if (previous != null &&
                    previous.IsValid &&
                    sameWorkingCopy)
                {
                    snapshot.RemoteRevision = previous.RemoteRevision;
                    snapshot.IsOutdated = previous.IsOutdated;
                    snapshot.CheckoutIncomplete = previous.CheckoutIncomplete;
                }

                snapshot.IsValid = true;

                token.ThrowIfCancellationRequested();

                if (scheduleHeavyData && !fromMemCache)
                {
                    _ = FillHeavySnapshotDataAsync(
                        snapshot,
                        path,
                        cacheKey,
                        token);
                }

                return snapshot;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogError(
                    $"[SVNBar] BuildSnapshotAsync failed: {ex.Message}");

                return snapshot;
            }
        }

        private async Task FillHeavySnapshotDataAsync(
    SVNProjectInfoSnapshot snapshot,
    string path,
    string cacheKey,
    CancellationToken token)
        {
            try
            {
                if (snapshot == null ||
                    string.IsNullOrWhiteSpace(path))
                {
                    return;
                }

                while (SvnRunner.ActiveOperationsCount > 0)
                {
                    token.ThrowIfCancellationRequested();

                    if (_state == BarState.Updating)
                        return;

                    await Task.Delay(500, token);
                }

                token.ThrowIfCancellationRequested();

                if (_state == BarState.Updating)
                    return;

                var remoteTask = SvnRunner.RunAsync(
                    "info -r HEAD --show-item last-changed-revision",
                    path,
                    token: token);

                string wcRoot = await GetWorkingCopyRootAsync(
                    path,
                    token);

                token.ThrowIfCancellationRequested();

                var sizeTask = GetSizesForNestedAsync(
                    path,
                    wcRoot,
                    token);

                var incompleteTask = CheckCheckoutIncompleteAsync(
                    path,
                    token);

                string remoteRevRaw = null;

                try
                {
                    remoteRevRaw = await remoteTask;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                  
                }

                (string WorkingSize, string TotalSize) sizes =
                    ("Size unknown", "Size unknown");

                try
                {
                    sizes = await sizeTask;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                   
                }

                bool? incomplete = null;

                try
                {
                    incomplete = await incompleteTask;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                   
                }

                token.ThrowIfCancellationRequested();

                if (_state == BarState.Updating)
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

                    try
                    {

                        bool saved = ProjectSettings.UpdateProject(path, p =>
                        {
                            p.cachedWorkingSize = sizes.WorkingSize;
                            p.cachedTotalSize = sizes.TotalSize;
                        });

                        if (!saved)
                        {
                            Debug.LogWarning(
                                $"[SVNBar] Size cache was not saved. " +
                                $"Project not found for workingDir: '{path}'");
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning(
                            $"[SVNBar] Failed to persist sizes for '{path}': {ex.Message}");
                    }

                    if (sizeChanged)
                        changed = true;
                }

                if (!string.IsNullOrWhiteSpace(remoteRevRaw) &&
                    remoteRevRaw.IndexOf(
                        "Error",
                        StringComparison.OrdinalIgnoreCase) < 0 &&
                    remoteRevRaw.IndexOf(
                        "svn: E",
                        StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string remoteRevision = remoteRevRaw.Trim();

                    if (snapshot.RemoteRevision != remoteRevision)
                        changed = true;

                    snapshot.RemoteRevision = remoteRevision;

                    if (int.TryParse(snapshot.Revision, out int localRev) &&
                        int.TryParse(remoteRevision, out int remoteRev))
                    {
                        bool newOutdated = remoteRev > localRev;

                        if (snapshot.IsOutdated != newOutdated)
                            changed = true;

                        snapshot.IsOutdated = newOutdated;
                    }
                }

                if (incomplete.HasValue)
                {
                    bool incompleteValue = incomplete.Value;

                    bool incompleteChanged =
                        snapshot.CheckoutIncomplete != incompleteValue;

                    snapshot.CheckoutIncomplete = incompleteValue;
                    _checkoutIncomplete = incompleteValue;

                    if (incompleteChanged)
                        changed = true;
                }

                string interruptReason =
                    svnManager?.GetUpdateInterruptedReason(path);

                bool newInterrupted =
                    !string.IsNullOrEmpty(interruptReason);

                bool interruptedChanged =
                    snapshot.UpdateInterrupted != newInterrupted ||
                    snapshot.UpdateInterruptedReason != interruptReason;

                snapshot.UpdateInterrupted = newInterrupted;
                snapshot.UpdateInterruptedReason = interruptReason;

                if (interruptedChanged)
                    changed = true;

                token.ThrowIfCancellationRequested();

                bool canRender =
                    _state == BarState.Idle ||
                    _state == BarState.PostUpdate;

                if (changed &&
                    canRender &&
                    ReferenceEquals(svnManager.CurrentSnapshot, snapshot))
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
                Debug.LogWarning(
                    $"[SVNBar] FillHeavySnapshotDataAsync failed: {ex.Message}");
            }
        }

        public void BeginCheckout(
            string projectName,
            string workingDir)
        {
            if (_disposed || _state != BarState.Idle)
                return;

            _state = BarState.Updating;

            CancelSnapshotWork();

            var current = svnManager.CurrentSnapshot;

            bool replaceSnapshot =
                current == null ||
                !string.Equals(
                    current.ProjectName,
                    projectName,
                    StringComparison.OrdinalIgnoreCase);

            if (!replaceSnapshot &&
                !string.IsNullOrWhiteSpace(current.WorkingDir) &&
                !string.IsNullOrWhiteSpace(workingDir))
            {
                replaceSnapshot = !string.Equals(
                    current.WorkingDir,
                    workingDir,
                    StringComparison.OrdinalIgnoreCase);
            }

            if (replaceSnapshot)
            {
                svnManager.CurrentSnapshot = new SVNProjectInfoSnapshot
                {
                    ProjectName = projectName,
                    WorkingDir = workingDir,
                    WorkingCopySize = "...",
                    RepoTotalSize = "...",
                    IsValid = true
                };
            }

            var snapshot = svnManager.CurrentSnapshot;

            if (snapshot != null)
            {
                if (string.IsNullOrWhiteSpace(snapshot.WorkingDir))
                    snapshot.WorkingDir = workingDir;

                if (string.IsNullOrWhiteSpace(snapshot.ProjectName))
                    snapshot.ProjectName = projectName;
            }

            SetContent(
                BuildUpdatingContent(
                    projectName,
                    snapshot?.WorkingCopySize ?? "...",
                    snapshot?.RepoTotalSize ?? "..."),
                "BeginCheckout");

            var newMonitorCts = new CancellationTokenSource();

            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                newMonitorCts);

            SVNShared.CancelAndDisposeLater(oldMonitorCts);

            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                _ = RunSizeMonitor(
                    workingDir,
                    newMonitorCts.Token);
            }
        }

        public async Task EndCheckout(
            SVNProjectInfoSnapshot fallbackSnapshot)
        {
            await EndUpdate(fallbackSnapshot);
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            _state = BarState.Idle;

            var oldMonitorCts = Interlocked.Exchange(
                ref _monitorCts,
                null);

            SVNShared.CancelAndDisposeLater(oldMonitorCts);

            CancelSnapshotWork();
        }
    }
}
