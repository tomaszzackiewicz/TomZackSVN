using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using TMPro;
using UnityEngine;

namespace SVN.Core
{
    public class SVNBranchTag : SVNBase, IDisposable
    {
        private DateTime _lastDeleteBranchClickTime = DateTime.MinValue;
        private DateTime _lastDeleteTagClickTime = DateTime.MinValue;
        private string _cachedRepoRoot;
        private string _cachedRepoRootWorkingDir;
        private int _repoRootCacheVersion;
        private CancellationTokenSource _refreshCts;
        private CancellationTokenSource _operationCts;
        private readonly SemaphoreSlim _operationLock = new(1, 1);
        private int _disposed;
        private int _activeOperationCalls;
        private int _operationLockDisposed;
        private bool _hasLoadedBranchEntries;
        private bool _hasLoadedTagEntries;

        private enum RefreshMode
        {
            Auto,
            Manual,
            MustRun
        }

        private const int DuplicateRefreshWindowSeconds = 5;

        private readonly object _refreshStateLock = new();
        private Task _activeRefreshTask;
        private string _activeRefreshWorkingDir;
        private bool _refreshAgainRequested;
        private RefreshMode _refreshAgainMode;
        private DateTime _lastRefreshCompletedUtc = DateTime.MinValue;
        private string _lastRefreshSignature;
        private string[] _lastBranches;
        private string[] _lastTags;
        private string _lastCurrentBranch;
        private string _lastCurrentTag;
        private string _lastSourceRelativePath;

        private readonly object _repoRootCacheLock = new();
        private readonly object _deleteConfirmationLock = new();
        private readonly object _entryCacheLock = new();

        private string _pendingDeleteBranchName;
        private string _pendingDeleteTagName;
        private string _pendingDeleteBranchWorkingDir;
        private string _pendingDeleteTagWorkingDir;

        private readonly HashSet<string> _knownBranchEntries = new(StringComparer.Ordinal);
        private readonly HashSet<string> _knownTagEntries = new(StringComparer.Ordinal);

        [Obsolete("Automatic orphan-file cleanup is disabled to prevent accidental data loss.")]
        public bool CleanupOrphanedAfterSwitch
        {
            get => false;
            set { }
        }

        // Kept for settings/UI compatibility. Ancestry handling for switches
        // is implemented inside SvnSwitchOperations.
        public bool AutoRetryIgnoreAncestry { get; set; } = false;

        public SVNBranchTag(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();

            if (manager != null)
                manager.OnProjectChanged += OnProjectChangedHandler;
        }

        private bool IsInactive() => Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown;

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

        private static string QuoteSvnArg(string value)
        {
            return $"\"{SVNShared.EscapeSvnArg(value ?? string.Empty)}\"";
        }

        // Marks faulted/canceled tasks as observed so abandoned tasks never raise
        // UnobservedTaskException on the finalizer thread.
        private static void ObserveExceptions(Task task)
        {
            _ = task.ContinueWith(
                static t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            CancelOperation();
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));
            InvalidateRepoRootCache();

            lock (_entryCacheLock)
            {
                _knownBranchEntries.Clear();
                _knownTagEntries.Clear();
                _hasLoadedBranchEntries = false;
                _hasLoadedTagEntries = false;
            }

            lock (_refreshStateLock)
            {
                _refreshAgainRequested = false;
                _refreshAgainMode = RefreshMode.Auto;
                _lastRefreshCompletedUtc = DateTime.MinValue;
                _lastRefreshSignature = null;
                _lastBranches = null;
                _lastTags = null;
                _lastCurrentBranch = null;
                _lastCurrentTag = null;
                _lastSourceRelativePath = null;
            }

            lock (_deleteConfirmationLock)
            {
                _lastDeleteBranchClickTime = DateTime.MinValue;
                _lastDeleteTagClickTime = DateTime.MinValue;
                _pendingDeleteBranchName = null;
                _pendingDeleteTagName = null;
                _pendingDeleteBranchWorkingDir = null;
                _pendingDeleteTagWorkingDir = null;
            }

            if (svnManager != null)
                svnManager.OnProjectChanged -= OnProjectChangedHandler;

            DisposeOperationLockIfIdle();
            GC.SuppressFinalize(this);
        }

        public void CancelOperation()
        {
            try
            {
                CancellationTokenSource cts = Volatile.Read(ref _operationCts);
                if (cts == null || cts.IsCancellationRequested)
                    return;

                cts.Cancel();
                if (!SVNLogBridge.IsShuttingDown)
                    LogInfo($"<color={SVNColors.LogAlert}>>Cancellation requested...</color>");
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void InvalidateRepoRootCache()
        {
            lock (_repoRootCacheLock)
            {
                _cachedRepoRoot = null;
                _cachedRepoRootWorkingDir = null;
                _repoRootCacheVersion++;
            }
        }

        private async Task RunWithOperationLockAsync(Func<CancellationToken, Task> action, Action onLockAcquired = null)
        {
            if (action == null || IsInactive())
                return;

            Interlocked.Increment(ref _activeOperationCalls);
            bool hasLock = false;

            try
            {
                if (IsInactive())
                    return;

                try
                {
                    hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!hasLock)
                {
                    if (!IsInactive())
                        LogInfo($"<color={SVNColors.LogAlert}>>Another branch/tag operation is already in progress.</color>");
                    return;
                }

                try
                {
                    onLockAcquired?.Invoke();
                }
                catch (Exception ex)
                {
                    if (!IsInactive())
                        LogErrorLocal($"[Operation Error] {ex.Message}");
                    return;
                }

                var localCts = new CancellationTokenSource();
                CancellationTokenSource previousCts = Interlocked.Exchange(ref _operationCts, localCts);
                if (previousCts != null && !ReferenceEquals(previousCts, localCts))
                    SVNShared.CancelAndDisposeLater(previousCts);

                try
                {
                    if (IsInactive())
                        return;

                    await action(localCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (!IsInactive())
                        LogInfo($"<color={SVNColors.LogAlert}>>Operation cancelled.</color>");
                }
                catch (Exception ex)
                {
                    if (!IsInactive())
                        LogErrorLocal($"[Operation Error] {ex.Message}");
                }
                finally
                {
                    Interlocked.CompareExchange(ref _operationCts, null, localCts);
                    SVNShared.CancelAndDisposeLater(localCts);
                }
            }
            finally
            {
                if (hasLock)
                {
                    try
                    {
                        _operationLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }

                if (Interlocked.Decrement(ref _activeOperationCalls) == 0)
                    DisposeOperationLockIfIdle();
            }
        }

        private void DisposeOperationLockIfIdle()
        {
            if (Volatile.Read(ref _disposed) == 0 || Volatile.Read(ref _activeOperationCalls) != 0)
                return;

            if (Interlocked.Exchange(ref _operationLockDisposed, 1) != 0)
                return;

            try
            {
                _operationLock.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private static async Task<T> ReadOnMainAsync<T>(Func<T> read, CancellationToken token, int timeoutMs = 5000)
        {
            if (read == null) throw new ArgumentNullException(nameof(read));
            if (SVNLogBridge.IsShuttingDown) throw new OperationCanceledException(token);
            token.ThrowIfCancellationRequested();

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            ObserveExceptions(tcs.Task);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            CancellationToken dispatchToken = timeoutCts.Token;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (SVNLogBridge.IsShuttingDown || dispatchToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled();
                    return;
                }
                try { tcs.TrySetResult(read()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            Task delayTask = Task.Delay(timeoutMs, dispatchToken);
            try
            {
                Task completed = await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);

                if (completed == tcs.Task)
                    return await tcs.Task.ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                throw new TimeoutException("Unity main-thread dispatcher did not return the requested UI value.");
            }
            finally
            {
                timeoutCts.Cancel();
                ObserveExceptions(delayTask);
            }
        }

        private void OnProjectChangedHandler(SVNProject project)
        {
            if (IsInactive()) return;

            string workingDir = GetWorkingDirSnapshot();

            lock (_deleteConfirmationLock)
            {
                _lastDeleteBranchClickTime = DateTime.MinValue;
                _lastDeleteTagClickTime = DateTime.MinValue;
                _pendingDeleteBranchName = null;
                _pendingDeleteTagName = null;
                _pendingDeleteBranchWorkingDir = null;
                _pendingDeleteTagWorkingDir = null;
            }

            if (ShouldSkipDuplicateProjectChange(workingDir))
                return;

            CancelOperation();

            var refreshCts = new CancellationTokenSource();
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, refreshCts));

            lock (_entryCacheLock)
            {
                _knownBranchEntries.Clear();
                _knownTagEntries.Clear();
                _hasLoadedBranchEntries = false;
                _hasLoadedTagEntries = false;
            }

            InvalidateRepoRootCache();

            bool panelVisible =
                IsDropdownVisible(svnUI?.BranchesDropdown) ||
                IsDropdownVisible(svnUI?.TagsDropdown);

            if (!panelVisible)
            {
                SVNLogBridge.LogToFile("[PERF] BranchTag panel hidden, lists deferred to open", "PERF");
                return;
            }

            PostToMainThread(() =>
            {
                if (IsInactive()) return;
                UpdateDropdown(svnUI?.BranchesDropdown, Array.Empty<string>(), "Loading...", false);
                UpdateDropdown(svnUI?.TagsDropdown, Array.Empty<string>(), "Loading...", false);
            });

            _ = RefreshOnProjectLoadedAsync(refreshCts);
        }

        private static bool IsDropdownVisible(TMP_Dropdown dropdown)
        {
            if (dropdown == null || !dropdown.gameObject.activeInHierarchy)
                return false;

            // Panel chowany przez CanvasGroup ma activeInHierarchy=true.
            foreach (CanvasGroup group in dropdown.GetComponentsInParent<CanvasGroup>(true))
            {
                if (group != null && group.alpha < 0.01f)
                    return false;
            }

            return true;
        }

        private bool ShouldSkipDuplicateProjectChange(string workingDir)
        {
            lock (_refreshStateLock)
            {
                bool activeForSameDir =
                    _activeRefreshTask != null &&
                    !_activeRefreshTask.IsCompleted &&
                    string.Equals(_activeRefreshWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase);

                if (activeForSameDir)
                    return true;

                string prefix = (workingDir ?? string.Empty).ToLowerInvariant() + "|";
                bool refreshedRecently =
                    _lastRefreshSignature != null &&
                    _lastRefreshSignature.StartsWith(prefix, StringComparison.Ordinal) &&
                    DateTime.UtcNow - _lastRefreshCompletedUtc < TimeSpan.FromSeconds(DuplicateRefreshWindowSeconds);

                return refreshedRecently;
            }
        }

        private async Task RefreshOnProjectLoadedAsync(CancellationTokenSource refreshCts)
        {
            try
            {
                if (IsInactive() || !IsCurrentRefresh(refreshCts)) return;
                await RequestRefreshAsync(RefreshMode.Auto, rerunIfActive: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsInactive() && IsCurrentRefresh(refreshCts))
                    LogWarning($"[BranchTag] Auto-refresh failed: {ex.Message}");
            }
        }

        private string GetWorkingDirSnapshot() => svnManager?.WorkingDir?.Trim();

        private bool IsReady()
        {
            if (IsInactive() || svnManager == null) return false;

            string workingDir = svnManager.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir)) return false;

            try { return SVNAssetLocator.IsWorkingCopy(workingDir); }
            catch { return false; }
        }

        private bool IsSameWorkingCopy(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir) || svnManager == null) return false;

            try
            {
                string current = svnManager.WorkingDir;
                if (string.IsNullOrWhiteSpace(current)) return false;

                string a = Path.GetFullPath(workingDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string b = Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private string EnsureRepoRoot()
        {
            if (IsInactive() || svnManager == null) return null;

            string workingDir = GetWorkingDirSnapshot();
            if (string.IsNullOrWhiteSpace(workingDir)) return null;

            string normalizedWorkingDir;
            try
            {
                normalizedWorkingDir = Path.GetFullPath(workingDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                normalizedWorkingDir = workingDir;
            }

            int version;
            lock (_repoRootCacheLock)
            {
                if (IsInactive() || !IsSameWorkingCopy(workingDir)) return null;

                if (!string.IsNullOrWhiteSpace(_cachedRepoRoot) &&
                    string.Equals(_cachedRepoRootWorkingDir, normalizedWorkingDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _cachedRepoRoot;
                }

                version = _repoRootCacheVersion;
            }

            // Slow I/O happens OUTSIDE the lock.
            string root;
            try
            {
                root = svnManager.GetRepoRoot()?.Trim().TrimEnd('/');
            }
            catch (Exception ex)
            {
                if (!IsInactive())
                    LogWarning($"[SVNBranchTag] GetRepoRoot failed: {ex.Message}");
                return null;
            }

            if (string.IsNullOrWhiteSpace(root) || IsInactive() || !IsSameWorkingCopy(workingDir))
                return null;

            lock (_repoRootCacheLock)
            {
                if (IsInactive() || !IsSameWorkingCopy(workingDir)) return null;

                if (!string.IsNullOrWhiteSpace(_cachedRepoRoot) &&
                    string.Equals(_cachedRepoRootWorkingDir, normalizedWorkingDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _cachedRepoRoot;
                }

                // Store only if the cache was not invalidated while we were querying.
                if (version == _repoRootCacheVersion)
                {
                    _cachedRepoRoot = root;
                    _cachedRepoRootWorkingDir = normalizedWorkingDir;
                }
            }

            return root;
        }

        private static async Task<string[]> GetRepoListAsync(string url, string workingDir, bool isBranches, CancellationToken token)
        {
            if (SVNLogBridge.IsShuttingDown) return Array.Empty<string>();

            var watch = Stopwatch.StartNew();
            string output;
            try
            {
                output = await SvnRunner.RunAsync($"list --xml --non-interactive {QuoteSvnArg(url)}", workingDir, false, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsSvnPathNotFoundError(ex) && Directory.Exists(workingDir))
            {
                watch.Stop();
                SVNLogBridge.LogToFile(
                    $"[PERF] BranchTag list {(isBranches ? "branches" : "tags")} path-not-found {watch.ElapsedMilliseconds} ms", "PERF");
                return Array.Empty<string>();
            }
            watch.Stop();

            if (string.IsNullOrWhiteSpace(output))
            {
                SVNLogBridge.LogToFile(
                    $"[PERF] BranchTag list {(isBranches ? "branches" : "tags")} empty {watch.ElapsedMilliseconds} ms", "PERF");
                return Array.Empty<string>();
            }

            XDocument document;
            try { document = ParseXmlSafe(output); }
            catch (Exception ex) { throw new InvalidDataException("SVN list returned invalid XML.", ex); }

            string[] entries = ParseListEntries(document.Root?.Element("list"), isBranches);
            SVNLogBridge.LogToFile(
                $"[PERF] BranchTag list {(isBranches ? "branches" : "tags")} ok {watch.ElapsedMilliseconds} ms, entries={entries.Length}", "PERF");
            return entries;
        }

        private static async Task<(string[] branches, string[] tags)> GetRepoListsAsync(
    string branchesUrl, string tagsUrl, string workingDir, CancellationToken token)
        {
            if (SVNLogBridge.IsShuttingDown)
                return (Array.Empty<string>(), Array.Empty<string>());

            // Two separate invocations run in parallel in SvnRunner.
            // One invocation with two targets is sequential inside svn
            // and takes twice as long.
            Task<string[]> branchesTask = GetRepoListAsync(branchesUrl, workingDir, true, token);
            Task<string[]> tagsTask = GetRepoListAsync(tagsUrl, workingDir, false, token);
            await Task.WhenAll(branchesTask, tagsTask).ConfigureAwait(false);
            return (await branchesTask.ConfigureAwait(false),
                    await tagsTask.ConfigureAwait(false));
        }

        private static string GetListCachePath(string signature)
        {
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SVNClient", "BranchTagCache");

            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(
                    System.Text.Encoding.UTF8.GetBytes(signature ?? string.Empty));
                string name = BitConverter.ToString(hash).Replace("-", "") + ".txt";
                return System.IO.Path.Combine(dir, name);
            }
        }

        private static bool TryLoadListCache(
    string signature, out string[] branches, out string[] tags, out double ageMinutes)
        {
            branches = Array.Empty<string>();
            tags = Array.Empty<string>();
            ageMinutes = double.MaxValue;

            try
            {
                string path = GetListCachePath(signature);
                if (!System.IO.File.Exists(path)) return false;

                ageMinutes = (DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(path)).TotalMinutes;
                if (ageMinutes < 0) ageMinutes = 0;

                var branchList = new List<string>();
                var tagList = new List<string>();
                List<string> current = null;

                foreach (string line in System.IO.File.ReadAllLines(path))
                {
                    if (line == "[branches]") { current = branchList; continue; }
                    if (line == "[tags]") { current = tagList; continue; }
                    if (current != null && !string.IsNullOrWhiteSpace(line))
                        current.Add(line.Trim());
                }

                branches = branchList.ToArray();
                tags = tagList.ToArray();
                return true;
            }
            catch
            {
                branches = Array.Empty<string>();
                tags = Array.Empty<string>();
                ageMinutes = double.MaxValue;
                return false;
            }
        }

        private static void SaveListCache(string signature, string[] branches, string[] tags)
        {
            try
            {
                string path = GetListCachePath(signature);
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));

                var lines = new List<string> { "[branches]" };
                if (branches != null) lines.AddRange(branches);
                lines.Add("[tags]");
                if (tags != null) lines.AddRange(tags);

                System.IO.File.WriteAllLines(path, lines);
            }
            catch
            {
                // Cache is best effort only.
            }
        }

        private static string[] ParseListEntries(XElement list, bool isBranches)
        {
            if (list == null) return Array.Empty<string>();

            return list.Elements("entry")
                .Where(e => string.Equals((string)e.Attribute("kind"), "dir", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Element("name")?.Value?.TrimEnd('/'))
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => isBranches && string.Equals(n, "trunk", StringComparison.Ordinal) ? "branches/trunk" : n)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n, StringComparer.Ordinal)
                .ToArray();
        }

        public Task RefreshIfEmpty() => Task.Run(RefreshIfEmptyCore);

        private async Task RefreshIfEmptyCore()
        {
            if (IsInactive()) return;
            if (!IsReady()) return;

            bool needsRefresh;
            try
            {
                needsRefresh = await ReadOnMainAsync(() =>
                {
                    bool branchesEmpty = svnUI?.BranchesDropdown != null && NeedsInitialRefresh("branches");
                    bool tagsEmpty = svnUI?.TagsDropdown != null && NeedsInitialRefresh("tags");
                    return branchesEmpty || tagsEmpty;
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (TimeoutException ex)
            {
                if (!IsInactive())
                    LogWarning($"[Refresh] Could not read dropdown state: {ex.Message}");
                return;
            }

            if (needsRefresh)
                await RequestRefreshAsync(RefreshMode.Auto).ConfigureAwait(false);
        }

        private bool IsCurrentRefresh(CancellationTokenSource source)
        {
            return source != null &&
                   !IsInactive() &&
                   ReferenceEquals(Volatile.Read(ref _refreshCts), source);
        }

        private bool IsValidEntrySelection(string text, string subFolder)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string value = text.Trim();

            if (subFolder == "branches" && string.Equals(value, "trunk", StringComparison.Ordinal))
                return true;

            lock (_entryCacheLock)
            {
                return subFolder == "branches"
                    ? _knownBranchEntries.Contains(value)
                    : subFolder == "tags" && _knownTagEntries.Contains(value);
            }
        }

        private bool NeedsInitialRefresh(string subFolder)
        {
            lock (_entryCacheLock)
            {
                // An empty list is a valid result (e.g. a repo with no tags),
                // not a reason to refresh again on every call.
                if (subFolder == "branches")
                    return !_hasLoadedBranchEntries;

                if (subFolder == "tags")
                    return !_hasLoadedTagEntries;

                return false;
            }
        }

        private static void UpdateDropdown(
            TMP_Dropdown dropdown,
            string[] items,
            string emptyMsg,
            bool includeTrunk,
            string currentBranchName = null)
        {
            if (dropdown == null) return;

            string previousSelection = GetSelectedDropdownValue(dropdown);

            bool showTrunk = includeTrunk &&
                             !string.Equals(emptyMsg, "Error", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(emptyMsg, "Not ready", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(emptyMsg, "Loading...", StringComparison.OrdinalIgnoreCase);

            var options = new List<string>((items?.Length ?? 0) + 2);
            if (showTrunk) options.Add("trunk");

            if (items != null)
            {
                foreach (var item in items)
                {
                    string clean = item?.Trim().TrimEnd('/');
                    if (string.IsNullOrEmpty(clean)) continue;
                    if (showTrunk && string.Equals(clean, "trunk", StringComparison.Ordinal)) continue;
                    options.Add(clean);
                }
            }

            if (options.Count == 0) options.Add(emptyMsg);

            dropdown.ClearOptions();
            dropdown.AddOptions(options);

            string targetSelection = null;
            if (!string.IsNullOrWhiteSpace(currentBranchName) &&
                options.Any(o => string.Equals(o, currentBranchName, StringComparison.Ordinal)))
                targetSelection = currentBranchName;
            else if (!string.IsNullOrWhiteSpace(previousSelection) &&
                     options.Any(o => string.Equals(o, previousSelection, StringComparison.Ordinal)))
                targetSelection = previousSelection;

            int indexToSelect = 0;
            if (targetSelection != null)
            {
                int found = options.FindIndex(o => string.Equals(o, targetSelection, StringComparison.Ordinal));
                if (found >= 0) indexToSelect = found;
            }

            dropdown.SetValueWithoutNotify(indexToSelect);
            dropdown.RefreshShownValue();
        }

        // Public entry points never run synchronous I/O on the caller's (main) thread.
        public Task RefreshUnifiedList() => RequestRefreshAsync(RefreshMode.Manual);

        // Single-flight refresh scheduler. Auto/manual requests arriving while a
        // refresh is running join it instead of starting a duplicate cycle.
        // A forced request (after create/delete/switch) or a request for a
        // different working copy schedules exactly one extra pass.
        private Task RequestRefreshAsync(RefreshMode mode, bool rerunIfActive = false)
        {
            if (IsInactive())
                return Task.CompletedTask;

            string workingDir = GetWorkingDirSnapshot();
            Task refreshTask;

            lock (_refreshStateLock)
            {
                if (_activeRefreshTask != null && !_activeRefreshTask.IsCompleted)
                {
                    if (rerunIfActive ||
                        !string.Equals(_activeRefreshWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase))
                    {
                        _refreshAgainRequested = true;
                        if (mode > _refreshAgainMode)
                            _refreshAgainMode = mode;
                    }

                    refreshTask = _activeRefreshTask;
                }
                else
                {
                    _activeRefreshWorkingDir = workingDir;
                    _refreshAgainRequested = false;
                    _refreshAgainMode = RefreshMode.Auto;
                    _activeRefreshTask = Task.Run(() => RefreshWorkerAsync(mode));
                    refreshTask = _activeRefreshTask;
                }
            }

            ObserveExceptions(refreshTask);
            return refreshTask;
        }

        private async Task RefreshWorkerAsync(RefreshMode mode)
        {
            while (true)
            {
                try
                {
                    await RefreshUnifiedListCore(null, mode).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!IsInactive())
                        LogWarning($"[Refresh] Worker failed: {ex.Message}");
                }

                string nextWorkingDir = GetWorkingDirSnapshot();

                lock (_refreshStateLock)
                {
                    if (IsInactive() || !_refreshAgainRequested)
                    {
                        _activeRefreshTask = null;
                        _activeRefreshWorkingDir = null;
                        _refreshAgainRequested = false;
                        _refreshAgainMode = RefreshMode.Auto;
                        return;
                    }

                    mode = _refreshAgainMode;
                    _refreshAgainRequested = false;
                    _refreshAgainMode = RefreshMode.Auto;
                    _activeRefreshWorkingDir = nextWorkingDir;
                }
            }
        }

        // Skips a duplicate refresh for the same working copy, repo root and
        // path settings, restoring the last known lists so the UI and the
        // entry cache stay consistent even if they were cleared meanwhile.
        private bool TrySkipDuplicateRefresh(string signature, CancellationTokenSource refreshCts, int windowSeconds)
        {
            if (!IsCurrentRefresh(refreshCts))
                return true;

            string[] branches;
            string[] tags;
            string currentBranch;
            string currentTag;
            string sourceRelativePath;

            lock (_refreshStateLock)
            {
                if (_lastBranches == null || _lastTags == null)
                    return false;

                if (!string.Equals(_lastRefreshSignature, signature, StringComparison.Ordinal))
                    return false;

                if (DateTime.UtcNow - _lastRefreshCompletedUtc >= TimeSpan.FromSeconds(windowSeconds))
                    return false;

                branches = _lastBranches;
                tags = _lastTags;
                currentBranch = _lastCurrentBranch;
                currentTag = _lastCurrentTag;
                sourceRelativePath = _lastSourceRelativePath;
            }

            lock (_entryCacheLock)
            {
                _knownBranchEntries.Clear();
                foreach (string b in branches) _knownBranchEntries.Add(b);
                _knownTagEntries.Clear();
                foreach (string t in tags) _knownTagEntries.Add(t);
                _hasLoadedBranchEntries = true;
                _hasLoadedTagEntries = true;
            }

            PostToMainThread(() =>
            {
                if (!IsCurrentRefresh(refreshCts)) return;

                UpdateDropdown(svnUI?.BranchesDropdown, branches, "No branches", true, currentBranch);
                UpdateDropdown(svnUI?.TagsDropdown, tags, "No tags", false, currentTag);

                if (svnUI?.BranchSourcePathInput != null && !string.IsNullOrWhiteSpace(sourceRelativePath))
                    svnUI.BranchSourcePathInput.SetTextWithoutNotify(sourceRelativePath);
            });

            return true;
        }

        private async Task RefreshUnifiedListCore(CancellationTokenSource existingCts, RefreshMode mode = RefreshMode.Auto)
        {
            if (IsInactive()) return;
            if (svnUI?.BranchesDropdown == null && svnUI?.TagsDropdown == null) return;

            CancellationTokenSource newCts = existingCts ?? new CancellationTokenSource();
            if (existingCts == null)
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, newCts));

            if (!IsCurrentRefresh(newCts)) return;

            CancellationToken token = newCts.Token;
            string workingDir = GetWorkingDirSnapshot();
            var totalWatch = Stopwatch.StartNew();

            SVNLogBridge.LogToFile(
                $"[PERF] BranchTag refresh start mode={mode}, panelVisible=" +
                $"{IsDropdownVisible(svnUI?.BranchesDropdown) || IsDropdownVisible(svnUI?.TagsDropdown)}",
                "PERF");

            bool hasListCache = false;
            string[] cachedBranches = null;
            string[] cachedTags = null;

            try
            {
                if (!IsReady() || !IsSameWorkingCopy(workingDir))
                {
                    PostToMainThread(() =>
                    {
                        if (!IsCurrentRefresh(newCts)) return;
                        UpdateDropdown(svnUI?.BranchesDropdown, Array.Empty<string>(), "Not ready", false);
                        UpdateDropdown(svnUI?.TagsDropdown, Array.Empty<string>(), "Not ready", false);
                    });
                    return;
                }

                string repoRoot = EnsureRepoRoot();
                if (string.IsNullOrWhiteSpace(repoRoot))
                {
                    PostToMainThread(() =>
                    {
                        if (!IsCurrentRefresh(newCts)) return;
                        UpdateDropdown(svnUI?.BranchesDropdown, Array.Empty<string>(), "Not ready", false);
                        UpdateDropdown(svnUI?.TagsDropdown, Array.Empty<string>(), "Not ready", false);
                    });
                    return;
                }

                SvnPathSettings pathSettings = GetPathSettings(workingDir);

                string branchesRelative = pathSettings?.BranchesRepoPath?.Trim().Trim('/') ?? "branches";
                string tagsRelative = pathSettings?.TagsRepoPath?.Trim().Trim('/') ?? "tags";

                if (string.IsNullOrWhiteSpace(branchesRelative)) branchesRelative = "branches";
                if (string.IsNullOrWhiteSpace(tagsRelative)) tagsRelative = "tags";

                string refreshSignature =
                    (workingDir ?? string.Empty).ToLowerInvariant() + "|" +
                    repoRoot + "|" + branchesRelative + "|" + tagsRelative;

                string previousSignature;
                lock (_refreshStateLock)
                    previousSignature = _lastRefreshSignature;

                int duplicateWindowSeconds =
                    mode == RefreshMode.MustRun ? 0 :
                    mode == RefreshMode.Manual ? 1 :
                    DuplicateRefreshWindowSeconds;

                if (duplicateWindowSeconds > 0 &&
                    TrySkipDuplicateRefresh(refreshSignature, newCts, duplicateWindowSeconds))
                {
                    return;
                }

                hasListCache = TryLoadListCache(
                    refreshSignature, out cachedBranches, out cachedTags, out double cacheAgeMinutes);

                if (hasListCache)
                {
                    SVNLogBridge.LogToFile(
                        $"[PERF] BranchTag list cache hit branches={cachedBranches.Length}, " +
                        $"tags={cachedTags.Length}, age={cacheAgeMinutes:F1} min, mode={mode}", "PERF");

                    // FIX: prog swiezosci 240 min, nie 10. Przy 10 min
                    // kazdy restart po przerwie placil 3 s za te same listy.
                    if (mode == RefreshMode.Auto && cacheAgeMinutes < 240)
                    {
                        string currentUrl = svnManager?.RepositoryUrl;
                        string currentBranch = GetCurrentBranchSelection(currentUrl, repoRoot);
                        string currentTag = GetCurrentTagSelection(currentUrl, repoRoot);
                        string sourceRelativePath = GetRelativePathFromUrl(currentUrl, repoRoot);

                        lock (_entryCacheLock)
                        {
                            if (!IsCurrentRefresh(newCts) || !IsSameWorkingCopy(workingDir)) return;
                            _knownBranchEntries.Clear();
                            foreach (string b in cachedBranches) _knownBranchEntries.Add(b);
                            _knownTagEntries.Clear();
                            foreach (string t in cachedTags) _knownTagEntries.Add(t);
                            _hasLoadedBranchEntries = true;
                            _hasLoadedTagEntries = true;
                        }

                        string[] branchesSnapshot = cachedBranches;
                        string[] tagsSnapshot = cachedTags;
                        PostToMainThread(() =>
                        {
                            if (!IsCurrentRefresh(newCts)) return;
                            UpdateDropdown(svnUI?.BranchesDropdown, branchesSnapshot, "No branches", true, currentBranch);
                            UpdateDropdown(svnUI?.TagsDropdown, tagsSnapshot, "No tags", false, currentTag);

                            if (svnUI?.BranchSourcePathInput != null && !string.IsNullOrWhiteSpace(sourceRelativePath))
                                svnUI.BranchSourcePathInput.SetTextWithoutNotify(sourceRelativePath);
                        });

                        lock (_refreshStateLock)
                        {
                            _lastRefreshSignature = refreshSignature;
                            _lastRefreshCompletedUtc = DateTime.UtcNow;
                            _lastBranches = cachedBranches;
                            _lastTags = cachedTags;
                            _lastCurrentBranch = currentBranch;
                            _lastCurrentTag = currentTag;
                            _lastSourceRelativePath = sourceRelativePath;
                        }

                        totalWatch.Stop();
                        SVNLogBridge.LogToFile(
                            $"[PERF] BranchTag refresh total={totalWatch.ElapsedMilliseconds} ms, " +
                            $"source=cache-fresh, age={cacheAgeMinutes:F1} min, server=skipped", "PERF");
                        LogSuccess("[Refresh Complete] UI synchronized (cache).");
                        return;
                    }

                    string cachedCurrentBranch = null;
                    string cachedCurrentTag = null;
                    lock (_refreshStateLock)
                    {
                        if (string.Equals(_lastRefreshSignature, refreshSignature, StringComparison.Ordinal))
                        {
                            cachedCurrentBranch = _lastCurrentBranch;
                            cachedCurrentTag = _lastCurrentTag;
                        }
                    }

                    string[] staleBranches = cachedBranches;
                    string[] staleTags = cachedTags;
                    PostToMainThread(() =>
                    {
                        if (!IsCurrentRefresh(newCts)) return;
                        UpdateDropdown(svnUI?.BranchesDropdown, staleBranches, "No branches", true, cachedCurrentBranch);
                        UpdateDropdown(svnUI?.TagsDropdown, staleTags, "No tags", false, cachedCurrentTag);
                    });
                }

                LogInfo("[Refresh] Syncing lists with server...");
                if (!string.Equals(previousSignature, refreshSignature, StringComparison.Ordinal))
                    LogInfo($"[Refresh] Branches path: {branchesRelative} | Tags path: {tagsRelative}");

                string branchesUrl = BuildRepositoryUrl(repoRoot, branchesRelative);
                string tagsUrl = BuildRepositoryUrl(repoRoot, tagsRelative);

                var listsWatch = Stopwatch.StartNew();
                Task<(string[] branches, string[] tags)> listsTask =
                    GetRepoListsAsync(branchesUrl, tagsUrl, workingDir, token);
                Task<string> currentUrlTask = SvnRunner.GetRepoUrlAsync(workingDir, token);
                ObserveExceptions(currentUrlTask);

                (string[] branches, string[] tags) = await listsTask.ConfigureAwait(false);
                listsWatch.Stop();

                token.ThrowIfCancellationRequested();
                if (!IsCurrentRefresh(newCts) || !IsSameWorkingCopy(workingDir)) return;

                string currentUrl2 = null;
                try { currentUrl2 = await currentUrlTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { LogWarning($"[Refresh] Could not determine current URL: {ex.Message}"); }

                token.ThrowIfCancellationRequested();
                if (!IsCurrentRefresh(newCts) || !IsSameWorkingCopy(workingDir)) return;

                lock (_entryCacheLock)
                {
                    if (!IsCurrentRefresh(newCts) || !IsSameWorkingCopy(workingDir)) return;
                    _knownBranchEntries.Clear();
                    foreach (string b in branches) _knownBranchEntries.Add(b);
                    _knownTagEntries.Clear();
                    foreach (string t in tags) _knownTagEntries.Add(t);
                    _hasLoadedBranchEntries = true;
                    _hasLoadedTagEntries = true;
                }

                SaveListCache(refreshSignature, branches, tags);

                string currentBranch2 = GetCurrentBranchSelection(currentUrl2, repoRoot);
                string currentTag2 = GetCurrentTagSelection(currentUrl2, repoRoot);
                string sourceRelativePath2 = GetRelativePathFromUrl(currentUrl2, repoRoot);

                PostToMainThread(() =>
                {
                    if (!IsCurrentRefresh(newCts)) return;

                    UpdateDropdown(svnUI?.BranchesDropdown, branches, "No branches", true, currentBranch2);
                    UpdateDropdown(svnUI?.TagsDropdown, tags, "No tags", false, currentTag2);

                    if (svnUI?.BranchSourcePathInput != null && !string.IsNullOrWhiteSpace(sourceRelativePath2))
                        svnUI.BranchSourcePathInput.SetTextWithoutNotify(sourceRelativePath2);
                });

                if (IsCurrentRefresh(newCts))
                {
                    lock (_refreshStateLock)
                    {
                        _lastRefreshSignature = refreshSignature;
                        _lastRefreshCompletedUtc = DateTime.UtcNow;
                        _lastBranches = branches;
                        _lastTags = tags;
                        _lastCurrentBranch = currentBranch2;
                        _lastCurrentTag = currentTag2;
                        _lastSourceRelativePath = sourceRelativePath2;
                    }

                    totalWatch.Stop();
                    SVNLogBridge.LogToFile(
                        $"[PERF] BranchTag refresh total={totalWatch.ElapsedMilliseconds} ms, " +
                        $"lists={listsWatch.ElapsedMilliseconds} ms, mode={mode}, " +
                        $"branches={branches.Length}, tags={tags.Length}", "PERF");
                    LogSuccess("[Refresh Complete] UI synchronized.");
                }
            }
            catch (OperationCanceledException)
            {
                if (IsCurrentRefresh(newCts)) LogWarning("[Refresh] Cancelled.");
            }
            catch (Exception ex)
            {
                if (!IsCurrentRefresh(newCts)) return;

                lock (_entryCacheLock)
                {
                    _knownBranchEntries.Clear();
                    _knownTagEntries.Clear();
                    _hasLoadedBranchEntries = false;
                    _hasLoadedTagEntries = false;
                }

                lock (_refreshStateLock)
                    _lastRefreshCompletedUtc = DateTime.MinValue;

                string msg = ex.Message ?? "";
                if (msg.Contains("Permission denied") || msg.Contains("publickey") || msg.Contains("E170013"))
                    LogWarning("[Refresh] SSH connection failed. Check your key.");
                else
                    LogErrorLocal($"[Refresh Error] {msg}");

                PostToMainThread(() =>
                {
                    if (!IsCurrentRefresh(newCts)) return;

                    if (hasListCache)
                    {
                        UpdateDropdown(svnUI?.BranchesDropdown, cachedBranches, "No branches", true);
                        UpdateDropdown(svnUI?.TagsDropdown, cachedTags, "No tags", false);
                    }
                    else
                    {
                        UpdateDropdown(svnUI?.BranchesDropdown, Array.Empty<string>(), "Error", false);
                        UpdateDropdown(svnUI?.TagsDropdown, Array.Empty<string>(), "Error", false);
                    }
                });
            }
        }

        public Task CreateBranchFromTrunk() => RunWithOperationLockAsync(CreateBranchFromTrunkCore);
        public Task CreateBranchFromSelected() => RunWithOperationLockAsync(CreateBranchFromSelectedCore);

        private async Task CreateBranchFromTrunkCore(CancellationToken token)
        {
            (string name, string subFolder, string sourceRelativePath, string revision) = await ReadOnMainAsync(() =>
            (
                svnUI?.BranchNameInput?.text?.Trim(),
                (svnUI?.TypeSelector?.value ?? 0) == 0 ? "branches" : "tags",
                svnUI?.BranchSourcePathInput?.text?.Trim(),
                svnUI?.RevisionInput?.text?.Trim()
            ), token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            string workingDir = GetWorkingDirSnapshot();
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Create] SVN working copy is not ready.");
                return;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                LogErrorLocal("[Error] Branch/Tag name cannot be empty.");
                return;
            }

            string sourcePath = string.IsNullOrWhiteSpace(sourceRelativePath) ? "trunk" : sourceRelativePath;

            string repoRoot = EnsureRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot)) return;

            string revisionValue, cleanName, sourceUrl, targetUrl;
            try
            {
                revisionValue = ValidateRevision(revision);
                cleanName = ValidateEntryName(name);
                if (subFolder == "branches" && string.Equals(cleanName, "trunk", StringComparison.Ordinal))
                    throw new ArgumentException("The name 'trunk' is reserved for the main trunk.");

                sourceUrl = BuildRepositoryUrl(repoRoot, sourcePath);
                targetUrl = BuildSvnUrl(repoRoot, subFolder, cleanName);
            }
            catch (ArgumentException ex)
            {
                LogErrorLocal($"[Create] {ex.Message}");
                return;
            }

            if (!IsRepositoryRootUrl(sourceUrl, repoRoot) && IsSameOrDescendantUrl(targetUrl, sourceUrl))
            {
                LogErrorLocal("[Create] Destination cannot be the source directory or one of its subdirectories.");
                return;
            }

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            string message = revisionValue != null
                ? $"Created {subFolder}/{cleanName} from {sourcePath}@{revisionValue}"
                : $"Created {subFolder}/{cleanName} from {sourcePath}";

            string sourceWithRevision = revisionValue != null ? $"{sourceUrl}@{revisionValue}" : sourceUrl;
            string revisionArgument = revisionValue != null ? $"-r {revisionValue} " : string.Empty;
            string command = $"copy {revisionArgument}{QuoteSvnArg(sourceWithRevision)} {QuoteSvnArg(targetUrl)} -m {QuoteSvnArg(message)} --parents --non-interactive";

            if (!await ExecuteBranchTagCopyAsync(command, workingDir, sourceUrl, targetUrl, $"{subFolder}/{cleanName}", token).ConfigureAwait(false))
                return;

            token.ThrowIfCancellationRequested();

            LogSuccess(revisionValue != null
                ? $"Created: {cleanName} from {sourcePath} at revision {revisionValue}"
                : $"Created: {cleanName} from {sourcePath}");

            await RequestRefreshAsync(RefreshMode.MustRun, rerunIfActive: true).ConfigureAwait(false);
        }

        private async Task CreateBranchFromSelectedCore(CancellationToken token)
        {
            (string newName, string subFolder, string selected, string revision) = await ReadOnMainAsync(() =>
            {
                string sub = (svnUI?.TypeSelector?.value ?? 0) == 0 ? "branches" : "tags";
                TMP_Dropdown dropdown = sub == "branches" ? svnUI?.BranchesDropdown : svnUI?.TagsDropdown;
                return (svnUI?.BranchNameInput?.text?.Trim(), sub, GetSelectedDropdownValue(dropdown), svnUI?.RevisionInput?.text?.Trim());
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            string workingDir = GetWorkingDirSnapshot();
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Create] SVN working copy is not ready.");
                return;
            }

            if (string.IsNullOrWhiteSpace(newName))
            {
                LogErrorLocal("[Error] Branch/Tag name cannot be empty.");
                return;
            }

            if (!IsValidEntrySelection(selected, subFolder))
            {
                LogErrorLocal($"[Error] Please select a valid source {subFolder}.");
                return;
            }

            string repoRoot = EnsureRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot)) return;

            string revisionValue, cleanName, sourceRelativePath, sourceUrl, targetUrl;
            try
            {
                revisionValue = ValidateRevision(revision);
                cleanName = ValidateEntryName(newName);
                if (subFolder == "branches" && string.Equals(cleanName, "trunk", StringComparison.Ordinal))
                    throw new ArgumentException("The name 'trunk' is reserved for the main trunk.");

                sourceRelativePath = GetSelectedEntryRelativePath(subFolder, selected);
                sourceUrl = BuildRepositoryUrl(repoRoot, sourceRelativePath);
                targetUrl = BuildSvnUrl(repoRoot, subFolder, cleanName);
            }
            catch (ArgumentException ex)
            {
                LogErrorLocal($"[Create] {ex.Message}");
                return;
            }

            if (!IsRepositoryRootUrl(sourceUrl, repoRoot) && IsSameOrDescendantUrl(targetUrl, sourceUrl))
            {
                LogErrorLocal("[Create] Destination cannot be the source directory or one of its subdirectories.");
                return;
            }

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            PostToMainThread(() =>
            {
                if (!IsInactive() && IsSameWorkingCopy(workingDir) && svnUI?.BranchSourcePathInput != null)
                    svnUI.BranchSourcePathInput.SetTextWithoutNotify(sourceRelativePath);
            });

            string message = revisionValue != null
                ? $"Created {subFolder}/{cleanName} from {sourceRelativePath}@{revisionValue}"
                : $"Created {subFolder}/{cleanName} from {sourceRelativePath}";

            string sourceWithRevision = revisionValue != null ? $"{sourceUrl}@{revisionValue}" : sourceUrl;
            string revisionArgument = revisionValue != null ? $"-r {revisionValue} " : string.Empty;
            string command = $"copy {revisionArgument}{QuoteSvnArg(sourceWithRevision)} {QuoteSvnArg(targetUrl)} -m {QuoteSvnArg(message)} --parents --non-interactive";

            if (!await ExecuteBranchTagCopyAsync(command, workingDir, sourceUrl, targetUrl, $"{subFolder}/{cleanName}", token).ConfigureAwait(false))
                return;

            token.ThrowIfCancellationRequested();

            LogSuccess(revisionValue != null
                ? $"Created: {cleanName} from {sourceRelativePath} at revision {revisionValue}"
                : $"Created: {cleanName} from {sourceRelativePath}");

            await RequestRefreshAsync(RefreshMode.MustRun, rerunIfActive: true).ConfigureAwait(false);
        }

        public Task DeleteSelectedBranch() => DeleteSelectedEntryAsync("branches");
        public Task DeleteSelectedTag() => DeleteSelectedEntryAsync("tags");

        private async Task DeleteSelectedEntryAsync(string subFolder)
        {
            if (IsInactive())
                return;

            string workingDir = GetWorkingDirSnapshot();
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Delete] SVN working copy is not ready.");
                return;
            }

            string selected;
            try
            {
                selected = await ReadOnMainAsync(
                    () => GetSelectedDropdownValue(subFolder == "branches" ? svnUI?.BranchesDropdown : svnUI?.TagsDropdown),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (TimeoutException ex)
            {
                if (!IsInactive())
                    LogWarning($"[Delete] Could not read the selected entry: {ex.Message}");
                return;
            }
            catch (Exception ex)
            {
                if (!IsInactive())
                    LogErrorLocal($"[Delete] Could not read the selected entry: {ex.Message}");
                return;
            }

            if (!IsSameWorkingCopy(workingDir))
                return;

            if (!IsValidEntrySelection(selected, subFolder))
            {
                LogErrorLocal(subFolder == "branches"
                    ? "[Delete] Please select a valid branch."
                    : "[Delete] Please select a valid tag.");
                return;
            }

            if (subFolder == "branches" && string.Equals(selected, "trunk", StringComparison.Ordinal))
            {
                LogErrorLocal("[Delete] The main trunk is protected and cannot be deleted here.");
                return;
            }

            bool confirmed = subFolder == "branches"
                ? ConfirmDelete(ref _lastDeleteBranchClickTime, ref _pendingDeleteBranchName, ref _pendingDeleteBranchWorkingDir, selected, workingDir)
                : ConfirmDelete(ref _lastDeleteTagClickTime, ref _pendingDeleteTagName, ref _pendingDeleteTagWorkingDir, selected, workingDir);

            if (!confirmed)
                return;

            await RunWithOperationLockAsync(
                token => DeleteSelectedEntryCore(selected, subFolder, workingDir, token),
                () => ClearDeleteConfirmation(subFolder, selected, workingDir)).ConfigureAwait(false);
        }

        private void ClearDeleteConfirmation(string subFolder, string selected, string workingDir)
        {
            lock (_deleteConfirmationLock)
            {
                if (subFolder == "branches" &&
                    string.Equals(_pendingDeleteBranchName, selected, StringComparison.Ordinal) &&
                    string.Equals(_pendingDeleteBranchWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase))
                {
                    _lastDeleteBranchClickTime = DateTime.MinValue;
                    _pendingDeleteBranchName = null;
                    _pendingDeleteBranchWorkingDir = null;
                }
                else if (subFolder == "tags" &&
                         string.Equals(_pendingDeleteTagName, selected, StringComparison.Ordinal) &&
                         string.Equals(_pendingDeleteTagWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase))
                {
                    _lastDeleteTagClickTime = DateTime.MinValue;
                    _pendingDeleteTagName = null;
                    _pendingDeleteTagWorkingDir = null;
                }
            }
        }

        private async Task DeleteSelectedEntryCore(string selected, string subFolder, string workingDir, CancellationToken token)
        {
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
                throw new OperationCanceledException(token);

            await ExecuteRemoteDeleteTask(selected, subFolder, workingDir, token).ConfigureAwait(false);
        }

        private async Task ExecuteRemoteDeleteTask(string targetName, string subFolder, string workingDir, CancellationToken token)
        {
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Delete] SVN working copy is not ready.");
                return;
            }

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            string repoRoot = EnsureRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                LogErrorLocal("[Delete] Repository root is missing.");
                return;
            }

            string targetUrl;
            try { targetUrl = BuildSelectedEntryUrl(repoRoot, subFolder, targetName); }
            catch (ArgumentException ex)
            {
                LogErrorLocal($"[Delete] {ex.Message}");
                return;
            }

            string currentUrl = await SvnRunner.GetRepoUrlAsync(workingDir, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(currentUrl))
            {
                LogErrorLocal("[Delete] Could not determine current URL — aborting.");
                return;
            }

            if (IsSameOrDescendantUrl(currentUrl, targetUrl))
            {
                LogErrorLocal("[Delete] Deletion blocked: the working copy is on the selected branch/tag or inside it.");
                return;
            }

            if (!IsUrlInsideRepository(targetUrl, repoRoot))
            {
                LogErrorLocal("[Delete] Target URL is outside the current repository.");
                return;
            }

            string targetRelativePath = GetSelectedEntryRelativePath(subFolder, targetName);
            string msg = $"Deleted {targetRelativePath} via Unity SVN Tool";

            try
            {
                await DeleteRemotePathAsync(workingDir, targetUrl, msg, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsSvnPathNotFoundError(ex))
            {
                LogWarning($"[Delete] '{targetRelativePath}' no longer exists on the server. Refreshing lists.");
                await RequestRefreshAsync(RefreshMode.MustRun, rerunIfActive: true).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                LogErrorLocal($"[Delete] Failed: {ex.Message}");
                return;
            }

            token.ThrowIfCancellationRequested();

            LogSuccess($"[Delete] Deleted {targetRelativePath}.");
            await RequestRefreshAsync(RefreshMode.MustRun, rerunIfActive: true).ConfigureAwait(false);
        }

        private bool ConfirmDelete(
            ref DateTime lastClickTime,
            ref string pendingName,
            ref string pendingWorkingDir,
            string name,
            string workingDir)
        {
            lock (_deleteConfirmationLock)
            {
                DateTime now = DateTime.UtcNow;
                bool sameTarget = string.Equals(pendingName, name, StringComparison.Ordinal) &&
                                  string.Equals(pendingWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase);

                if (sameTarget && (now - lastClickTime).TotalSeconds <= 3.0)
                    return true;

                lastClickTime = now;
                pendingName = name;
                pendingWorkingDir = workingDir;
                LogWarning($"<b>[Double Click Required]</b> Click Delete again within 3 seconds to permanently delete: <color={SVNColors.LogAlert}>{name}</color>");
                return false;
            }
        }

        public Task DiffWithCurrent(bool isTag) => RunWithOperationLockAsync(token => DiffWithCurrentCore(isTag, token));

        private async Task DiffWithCurrentCore(bool isTag, CancellationToken token)
        {
            string selected = await ReadOnMainAsync(() =>
            {
                TMP_Dropdown dropdown = isTag ? svnUI?.TagsDropdown : svnUI?.BranchesDropdown;
                return GetSelectedDropdownValue(dropdown);
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            string subFolder = isTag ? "tags" : "branches";
            if (!IsValidEntrySelection(selected, subFolder))
            {
                LogErrorLocal("[Diff] Please select a valid branch/tag.");
                return;
            }

            string workingDir = GetWorkingDirSnapshot();
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Diff] SVN not ready.");
                return;
            }

            string repoRoot = EnsureRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot)) return;

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            string currentUrl = await SvnRunner.GetRepoUrlAsync(workingDir, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(currentUrl))
            {
                LogErrorLocal("[Diff] Could not determine current URL.");
                return;
            }

            string currentRootUrl = GetBranchRootUrl(currentUrl, repoRoot);
            if (string.IsNullOrWhiteSpace(currentRootUrl))
            {
                LogErrorLocal("[Diff] Current working-copy URL is outside the recognized repository root.");
                return;
            }

            string selectedUrl;
            try { selectedUrl = BuildSelectedEntryUrl(repoRoot, subFolder, selected); }
            catch (ArgumentException ex)
            {
                LogErrorLocal($"[Diff] {ex.Message}");
                return;
            }

            if (string.Equals(NormalizeUrl(currentRootUrl), NormalizeUrl(selectedUrl), StringComparison.Ordinal))
            {
                LogWarning($"[Diff] You are already on '{selected}'.");
                return;
            }

            string currentName = GetBranchNameFromUrl(currentRootUrl, repoRoot);
            LogInfo($"[Diff] {currentName} vs {selected}");

            string output = await SvnRunner.RunAsync(
                $"diff --summarize --non-interactive {QuoteSvnArg(currentRootUrl)} {QuoteSvnArg(selectedUrl)}",
                workingDir, false, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(output))
            {
                LogSuccess("[Diff] No differences found.");
                return;
            }

            var sb = new StringBuilder(4096);
            sb.AppendLine("=== SVN DIFF SUMMARY ===");
            sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"Current : {currentRootUrl}");
            sb.AppendLine($"Selected: {selectedUrl}");
            sb.AppendLine(new string('-', 60));

            int added = 0, modified = 0, deleted = 0;
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length < 3) continue;

                char textStatus = line[0];
                char propertyStatus = line[1];
                char status = textStatus != ' ' ? textStatus : propertyStatus;
                string path = line.Substring(2).Trim();
                if (string.IsNullOrWhiteSpace(path)) continue;

                if (textStatus == 'A' || propertyStatus == 'A') added++;
                else if (textStatus == 'D' || propertyStatus == 'D') deleted++;
                else if (textStatus == 'M' || propertyStatus == 'M') modified++;

                string decodedPath;
                try { decodedPath = Uri.UnescapeDataString(path); }
                catch { decodedPath = path; }

                sb.AppendLine($"[{status}] {decodedPath}");
            }

            sb.AppendLine(new string('-', 60));
            sb.AppendLine($"Added: {added} | Modified: {modified} | Deleted: {deleted}");
            sb.AppendLine($"Total: {added + modified + deleted}");

            string cachePath = SVNPrefs.TemporaryCachePath;
            if (string.IsNullOrWhiteSpace(cachePath))
            {
                LogErrorLocal("[Diff] Temporary cache path is not configured.");
                return;
            }

            Directory.CreateDirectory(cachePath);
            string fileName = $"Diff_{GetSafeFileName(currentName)}_vs_{GetSafeFileName(selected)}_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            string tempFilePath = Path.Combine(cachePath, fileName);

            await File.WriteAllTextAsync(tempFilePath, sb.ToString(), new UTF8Encoding(false), token).ConfigureAwait(false);
            SVNShared.CleanupOldFiles(cachePath, "Diff_*.txt", TimeSpan.FromHours(24));

            if (!IsInactive())
            {
                try { OpenDiffFile(tempFilePath); }
                catch (Exception ex) { LogWarning($"[Diff] Could not open file: {ex.Message}"); }
            }

            LogSuccess($"[Diff] Exported: {fileName}");
            LogInfo(
    $"<color={SVNColors.DiffAdded}>+{added}</color>  " +
    $"<color={SVNColors.DiffModified}>~{modified}</color>  " +
    $"<color={SVNColors.DiffDeleted}>-{deleted}</color>");
        }

        public Task ShowDetailsForSelected() => RunWithOperationLockAsync(ShowDetailsForSelectedCore);

        private async Task ShowDetailsForSelectedCore(CancellationToken token)
        {
            (string subFolder, string selected) = await ReadOnMainAsync(() =>
            {
                string sub = (svnUI?.TypeSelector?.value ?? 0) == 0 ? "branches" : "tags";
                TMP_Dropdown dropdown = sub == "branches" ? svnUI?.BranchesDropdown : svnUI?.TagsDropdown;
                return (sub, GetSelectedDropdownValue(dropdown));
            }, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (!IsValidEntrySelection(selected, subFolder))
            {
                LogErrorLocal("[Details] Please select a valid branch/tag.");
                return;
            }

            string workingDir = GetWorkingDirSnapshot();
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Details] SVN not ready.");
                return;
            }

            string repoRoot = EnsureRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot)) return;

            string branchUrl;
            try { branchUrl = BuildSelectedEntryUrl(repoRoot, subFolder, selected); }
            catch (ArgumentException ex)
            {
                LogErrorLocal($"[Details] {ex.Message}");
                return;
            }

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            LogInfo($"[Details] {selected} @ {branchUrl}");

            string logOutput = await SvnRunner.RunAsync(
                $"log {QuoteSvnArg(branchUrl)} --stop-on-copy --limit 1 -r 0:HEAD --verbose --xml --non-interactive",
                workingDir, false, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            string firstAuthor = "unknown", firstDate = "unknown", sourceBranch = "unknown";
            string sourceRevision = "N/A", creationRev = "N/A", commitMsg = "N/A";

            if (!string.IsNullOrWhiteSpace(logOutput))
            {
                try
                {
                    var document = ParseXmlSafe(logOutput);
                    var entry = document.Descendants("logentry").FirstOrDefault();
                    if (entry != null)
                    {
                        string revision = (string)entry.Attribute("revision");
                        if (!string.IsNullOrWhiteSpace(revision)) creationRev = $"r{revision}";

                        firstAuthor = entry.Element("author")?.Value ?? "unknown";
                        firstDate = entry.Element("date")?.Value ?? "unknown";
                        commitMsg = (entry.Element("msg")?.Value ?? "N/A").Replace("\r", " ").Replace("\n", " ").Trim();

                        var copyPath = entry.Elements("paths").Elements("path")
                            .FirstOrDefault(p => !string.IsNullOrWhiteSpace((string)p.Attribute("copyfrom-path")));

                        if (copyPath != null)
                        {
                            sourceBranch = ExtractBranchName((string)copyPath.Attribute("copyfrom-path"));
                            string copyRevision = (string)copyPath.Attribute("copyfrom-rev");
                            if (!string.IsNullOrWhiteSpace(copyRevision)) sourceRevision = $"r{copyRevision}";
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogWarning($"[Details] Could not parse SVN log XML: {ex.Message}");
                }
            }

            LogSuccess($"Name       : {selected}");
            LogInfo($"Created in : {creationRev}");
            LogInfo($"Created by : {firstAuthor}");

            if (DateTime.TryParse(firstDate, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed))
                LogInfo($"Created on : {parsed.ToLocalTime():yyyy-MM-dd HH:mm:ss} (local)");
            else
                LogInfo($"Created on : {firstDate}");

            LogInfo($"Source     : {sourceBranch} (at {sourceRevision})");

            if (!string.Equals(commitMsg, "N/A", StringComparison.Ordinal) && commitMsg.Length > 0)
            {
                if (commitMsg.Length > 100) commitMsg = commitMsg.Substring(0, 100) + "...";
                LogInfo($"Message    : {commitMsg}");
            }
        }

        private static string GetSafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "unnamed";
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' || c == '.' ? c : '_');
            string safe = sb.ToString().Trim('.', '_');
            return string.IsNullOrWhiteSpace(safe) ? "unnamed" : safe;
        }

        private static string ValidateEntryName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Name cannot be empty.");

            string value = name.Trim();

            if (value.Length > 200)
                throw new ArgumentException("Branch/tag name is too long (max 200 characters).");

            if (value == "." || value == "..")
                throw new ArgumentException("'.' and '..' are not valid branch/tag names.");

            if (value.IndexOf('/') >= 0 || value.IndexOf('\\') >= 0)
                throw new ArgumentException("Branch/tag name must be a single repository path component.");

            if (value.IndexOfAny(new[] { '<', '>', ':', '"', '|', '?', '*', '\0' }) >= 0)
                throw new ArgumentException("Name contains invalid characters.");

            if (value.Any(char.IsControl))
                throw new ArgumentException("Name contains control characters.");

            if (value.EndsWith("."))
                throw new ArgumentException("Name cannot end with a dot (invalid directory name on Windows).");

            // Windows reserves device names regardless of extension ("CON.txt", "COM1.log", ...).
            string stem = value.Split('.')[0].ToUpperInvariant();
            bool reserved =
                stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 &&
                 (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 stem[3] >= '1' && stem[3] <= '9');

            if (reserved)
                throw new ArgumentException($"'{value}' is a reserved name and cannot be used.");

            return value;
        }

        private static string ValidateRevision(string revisionText)
        {
            if (string.IsNullOrWhiteSpace(revisionText) ||
                string.Equals(revisionText.Trim(), "HEAD", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string value = revisionText.Trim();

            if (value.StartsWith("r", StringComparison.OrdinalIgnoreCase))
                value = value.Substring(1);

            if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long revision) && revision >= 0)
                return revision.ToString(CultureInfo.InvariantCulture);

            string dateValue = value;
            if (dateValue.Length >= 2 && dateValue[0] == '{' && dateValue[^1] == '}')
                dateValue = dateValue[1..^1].Trim();

            string[] dateFormats =
            {
                "yyyy-MM-dd",
                "yyyy-MM-dd HH:mm",
                "yyyy-MM-dd HH:mm:ss",
                "yyyy-MM-dd'T'HH:mm:ss'Z'",
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                "yyyy-MM-dd'T'HH:mm:sszzz",
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"
            };

            if (DateTimeOffset.TryParseExact(
                    dateValue,
                    dateFormats,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out DateTimeOffset parsedDate))
            {
                return "{" + parsedDate.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) + "}";
            }

            throw new ArgumentException(
                "Revision must be HEAD, a non-negative revision number, or an ISO date (optionally in braces). " +
                "BASE, COMMITTED and PREV apply only to working-copy paths, not repository URLs.");
        }

        private static string NormalizeRepositoryRelativePath(string path, string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Source path is empty.", nameof(path));

            string value = path.Trim();

            if (string.Equals(NormalizeUrl(value), NormalizeUrl(repoRoot), StringComparison.Ordinal))
                return string.Empty;

            if (value.StartsWith("^/", StringComparison.Ordinal))
            {
                value = value.Substring(2);
                if (value.Length == 0)
                    return string.Empty;
            }
            else if (value.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                if (value.IndexOf('?') >= 0 || value.IndexOf('#') >= 0)
                    throw new ArgumentException("Source URL cannot contain a query or fragment.");

                string normalizedInput = NormalizeUrl(value);
                string normalizedRoot = NormalizeUrl(repoRoot);

                if (!normalizedInput.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
                    throw new ArgumentException("Source URL must belong to the current repository.");

                string encodedRelativePath = normalizedInput.Substring(normalizedRoot.Length + 1);
                string[] encodedSegments = encodedRelativePath.Split('/');
                for (int i = 0; i < encodedSegments.Length; i++)
                {
                    string decodedSegment;
                    try { decodedSegment = Uri.UnescapeDataString(encodedSegments[i]); }
                    catch (UriFormatException) { throw new ArgumentException("Source URL contains invalid percent encoding."); }

                    if (decodedSegment.IndexOf('/') >= 0 || decodedSegment.IndexOf('\\') >= 0)
                        throw new ArgumentException("Source URL contains an encoded path separator.");

                    encodedSegments[i] = decodedSegment;
                }

                value = string.Join("/", encodedSegments);
            }
            else
            {
                value = value.Trim('/');
            }

            if (value.IndexOf('\\') >= 0 || value.IndexOf('\0') >= 0)
                throw new ArgumentException("Source path contains an invalid character.");

            string[] segments = value.Split('/');
            if (segments.Length == 0)
                throw new ArgumentException("Source path is empty.");

            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (string.IsNullOrWhiteSpace(segment) || segment == "." || segment == "..")
                    throw new ArgumentException("Source path contains an empty or invalid path segment.");

                if (segment.Any(char.IsControl))
                    throw new ArgumentException("Source path contains control characters.");
            }

            return string.Join("/", segments);
        }

        private static string BuildRepositoryUrl(string repoRoot, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new ArgumentException("Repository root is empty.", nameof(repoRoot));

            string root = repoRoot.Trim().TrimEnd('/');
            string path = NormalizeRepositoryRelativePath(relativePath, root);

            if (string.IsNullOrEmpty(path)) return root;

            string[] segments = path.Split('/');
            return root + "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
        }

        private static string BuildSvnUrl(string repoRoot, string subFolder, string name)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new ArgumentException("Repository root is empty.", nameof(repoRoot));

            if (subFolder != "branches" && subFolder != "tags")
                throw new ArgumentException("Repository destination must be 'branches' or 'tags'.", nameof(subFolder));

            string cleanName = ValidateEntryName(name);
            string root = repoRoot.TrimEnd('/');

            if (subFolder == "branches" && string.Equals(cleanName, "trunk", StringComparison.Ordinal))
                return $"{root}/trunk";

            return $"{root}/{subFolder}/{Uri.EscapeDataString(cleanName)}";
        }

        private static string BuildSelectedEntryUrl(string repoRoot, string subFolder, string selected)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new ArgumentException("Repository root is empty.", nameof(repoRoot));
            if (string.IsNullOrWhiteSpace(selected))
                throw new ArgumentException("Selected name is empty.", nameof(selected));
            if (subFolder != "branches" && subFolder != "tags")
                throw new ArgumentException("Entry type must be 'branches' or 'tags'.", nameof(subFolder));

            if (subFolder == "branches" && selected.StartsWith("branches/", StringComparison.Ordinal))
            {
                string branchName = ValidateEntryName(selected.Substring("branches/".Length));
                return BuildRepositoryUrl(repoRoot, $"branches/{branchName}");
            }

            return BuildSvnUrl(repoRoot, subFolder, selected);
        }

        private static string GetSelectedEntryRelativePath(string subFolder, string selected)
        {
            if (subFolder != "branches" && subFolder != "tags")
                throw new ArgumentException("Entry type must be 'branches' or 'tags'.", nameof(subFolder));
            if (string.IsNullOrWhiteSpace(selected))
                throw new ArgumentException("Selected name is empty.", nameof(selected));

            if (subFolder == "branches" && selected.StartsWith("branches/", StringComparison.Ordinal))
            {
                string branchName = ValidateEntryName(selected.Substring("branches/".Length));
                return $"branches/{branchName}";
            }

            string name = ValidateEntryName(selected);
            if (subFolder == "branches" && string.Equals(name, "trunk", StringComparison.Ordinal))
                return "trunk";

            return $"{subFolder}/{name}";
        }

        private static bool IsRepositoryRootUrl(string url, string repoRoot)
        {
            return string.Equals(NormalizeUrl(url), NormalizeUrl(repoRoot), StringComparison.Ordinal);
        }

        private static string NormalizeUrl(string url)
        {
            string value = (url ?? string.Empty).Trim().TrimEnd('/');
            int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd < 0)
                return NormalizePercentEncoding(value);

            int pathStart = value.IndexOf('/', schemeEnd + 3);
            if (pathStart < 0)
                return value.ToLowerInvariant();

            string authority = value.Substring(0, pathStart).ToLowerInvariant();
            string path = value.Substring(pathStart);
            return authority + NormalizePercentEncoding(path);
        }

        // Canonical form: decode percent-encoded UNRESERVED characters (%41 -> A),
        // uppercase the hex digits of everything else (%2f -> %2F). This makes
        // "A" and "%41" compare equal while keeping reserved encodings intact.
        private static string NormalizePercentEncoding(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('%') < 0)
                return value;

            var result = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '%' && i + 2 < value.Length && IsHexDigit(value[i + 1]) && IsHexDigit(value[i + 2]))
                {
                    char decoded = (char)((HexValue(value[i + 1]) << 4) | HexValue(value[i + 2]));
                    if (IsUnreservedUrlChar(decoded))
                    {
                        result.Append(decoded);
                    }
                    else
                    {
                        result.Append('%')
                              .Append(char.ToUpperInvariant(value[i + 1]))
                              .Append(char.ToUpperInvariant(value[i + 2]));
                    }
                    i += 2;
                }
                else
                {
                    result.Append(c);
                }
            }
            return result.ToString();
        }

        private static bool IsHexDigit(char c) =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

        private static int HexValue(char c) =>
            c <= '9' ? c - '0' : char.ToLowerInvariant(c) - 'a' + 10;

        private static bool IsUnreservedUrlChar(char c) =>
            (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
            c == '-' || c == '.' || c == '_' || c == '~';

        private static bool IsSameOrDescendantUrl(string candidateUrl, string parentUrl)
        {
            string candidate = NormalizeUrl(candidateUrl);
            string parent = NormalizeUrl(parentUrl);

            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(parent))
                return false;

            return string.Equals(candidate, parent, StringComparison.Ordinal) ||
                   candidate.StartsWith(parent + "/", StringComparison.Ordinal);
        }

        private static bool IsUrlInsideRepository(string url, string repoRoot)
        {
            string candidate = NormalizeUrl(url);
            string root = NormalizeUrl(repoRoot);

            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(root))
                return false;

            return string.Equals(candidate, root, StringComparison.Ordinal) ||
                   candidate.StartsWith(root + "/", StringComparison.Ordinal);
        }

        private static string GetRepositoryRelativePath(string url, string repoRoot)
        {
            string candidate = NormalizeUrl(url);
            string root = NormalizeUrl(repoRoot);

            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(root))
                return null;

            if (string.Equals(candidate, root, StringComparison.Ordinal))
                return string.Empty;

            if (!candidate.StartsWith(root + "/", StringComparison.Ordinal))
                return null;

            string relative = candidate.Substring(root.Length + 1);
            string[] encodedSegments = relative.Split('/');
            var decodedSegments = new string[encodedSegments.Length];

            for (int i = 0; i < encodedSegments.Length; i++)
            {
                string decodedSegment;
                try { decodedSegment = Uri.UnescapeDataString(encodedSegments[i]); }
                catch (UriFormatException) { return null; }

                if (string.IsNullOrEmpty(decodedSegment) ||
                    decodedSegment.IndexOf('/') >= 0 ||
                    decodedSegment.IndexOf('\\') >= 0 ||
                    decodedSegment == "." ||
                    decodedSegment == ".." ||
                    decodedSegment.Any(char.IsControl))
                {
                    return null;
                }

                decodedSegments[i] = decodedSegment;
            }

            return string.Join("/", decodedSegments);
        }

        private static string GetBranchRootUrl(string url, string repoRoot)
        {
            string relative = GetRepositoryRelativePath(url, repoRoot);
            if (string.IsNullOrEmpty(relative))
                return null;

            string[] parts = relative.Split('/');
            if (string.Equals(parts[0], "trunk", StringComparison.Ordinal))
                return BuildRepositoryUrl(repoRoot, "trunk");

            if (parts.Length >= 2 &&
                (string.Equals(parts[0], "branches", StringComparison.Ordinal) ||
                 string.Equals(parts[0], "tags", StringComparison.Ordinal)))
            {
                return BuildRepositoryUrl(repoRoot, $"{parts[0]}/{parts[1]}");
            }

            return null;
        }

        private static string GetBranchNameFromUrl(string url, string repoRoot)
        {
            string relative = GetRepositoryRelativePath(url, repoRoot);
            if (string.IsNullOrWhiteSpace(relative)) return "unknown";

            if (string.Equals(relative, "trunk", StringComparison.Ordinal) ||
                relative.StartsWith("trunk/", StringComparison.Ordinal))
                return "trunk";

            string[] parts = relative.Split('/');
            if (parts.Length >= 2 &&
                (string.Equals(parts[0], "branches", StringComparison.Ordinal) ||
                 string.Equals(parts[0], "tags", StringComparison.Ordinal)))
            {
                return string.Equals(parts[0], "branches", StringComparison.Ordinal) &&
                       string.Equals(parts[1], "trunk", StringComparison.Ordinal)
                    ? "branches_trunk"
                    : parts[1];
            }

            return parts[parts.Length - 1];
        }

        private static string GetRelativePathFromUrl(string url, string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;

            string relative = GetRepositoryRelativePath(url, repoRoot);
            if (relative == null) return null;

            return string.IsNullOrEmpty(relative) ? "trunk" : relative;
        }

        private static string GetCurrentBranchSelection(string currentUrl, string repoRoot)
        {
            string relative = GetRepositoryRelativePath(currentUrl, repoRoot);
            if (string.IsNullOrWhiteSpace(relative)) return null;

            if (string.Equals(relative, "trunk", StringComparison.Ordinal) ||
                relative.StartsWith("trunk/", StringComparison.Ordinal))
                return "trunk";

            string[] parts = relative.Split('/');
            if (parts.Length >= 2 && string.Equals(parts[0], "branches", StringComparison.Ordinal))
            {
                return string.Equals(parts[1], "trunk", StringComparison.Ordinal)
                    ? "branches/trunk"
                    : parts[1];
            }

            return null;
        }

        private static string GetCurrentTagSelection(string currentUrl, string repoRoot)
        {
            string relative = GetRepositoryRelativePath(currentUrl, repoRoot);
            if (string.IsNullOrWhiteSpace(relative)) return null;

            string[] parts = relative.Split('/');
            if (parts.Length >= 2 && string.Equals(parts[0], "tags", StringComparison.Ordinal))
                return parts[1];

            return null;
        }

        private static string ExtractBranchName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "unknown";

            string clean = path.Trim('/');

            if (string.Equals(clean, "trunk", StringComparison.Ordinal) ||
                clean.StartsWith("trunk/", StringComparison.Ordinal))
                return "trunk";

            string[] parts = clean.Split('/');
            if (parts.Length >= 2 &&
                (string.Equals(parts[0], "branches", StringComparison.Ordinal) ||
                 string.Equals(parts[0], "tags", StringComparison.Ordinal)))
            {
                return $"{parts[0]}/{parts[1]}";
            }

            return parts.Length > 0 ? parts[parts.Length - 1] : clean;
        }

        // E160013: path/file not found. W160013: URL non-existent in revision (info/list).
        // E200009: "Could not list all targets because some targets don't exist" (accompanies W160013).
        private static bool IsSvnPathNotFoundError(Exception exception) =>
            HasSvnErrorCode(exception, "E160013") ||
            HasSvnErrorCode(exception, "W160013") ||
            HasSvnErrorCode(exception, "E200009");

        private static bool IsSvnPathAlreadyExistsError(Exception exception) =>
            HasSvnErrorCode(exception, "E160020") || HasSvnErrorCode(exception, "E150002");

        private static bool HasSvnErrorCode(Exception exception, string errorCode)
        {
            if (exception == null || string.IsNullOrWhiteSpace(errorCode))
                return false;

            string message = GetExceptionMessages(exception);
            return message.IndexOf(errorCode, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetExceptionMessages(Exception exception)
        {
            var messages = new StringBuilder();
            for (Exception current = exception; current != null; current = current.InnerException)
            {
                if (messages.Length > 0) messages.AppendLine();
                messages.Append(current.Message);
            }
            return messages.ToString();
        }

        private static async Task<bool> IsDestinationAvailableAsync(string targetUrl, string workingDir, CancellationToken token)
        {
            try
            {
                // Trailing '@' clears any peg-revision ambiguity in the URL.
                await SvnRunner.RunAsync($"info {QuoteSvnArg(targetUrl + "@")} --non-interactive", workingDir, false, token)
                    .ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsSvnPathNotFoundError(ex) && Directory.Exists(workingDir))
            {
                return true;
            }
        }

        private async Task<bool> ExecuteBranchTagCopyAsync(
            string command,
            string workingDir,
            string sourceUrl,
            string targetUrl,
            string destination,
            CancellationToken token)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(targetUrl))
                {
                    bool available = await IsDestinationAvailableAsync(targetUrl, workingDir, token).ConfigureAwait(false);
                    if (!available)
                    {
                        LogErrorLocal($"[Create] Destination '{destination}' already exists. Choose a different name. No copy was started.");
                        return false;
                    }
                }

                await SvnRunner.RunAsync(command, workingDir, false, token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsSvnPathAlreadyExistsError(ex))
            {
                LogErrorLocal($"[Create] Destination '{destination}' already exists. Choose a different name. Existing repository data was not overwritten.");
                return false;
            }
            catch (Exception ex) when (IsSvnPathNotFoundError(ex))
            {
                LogErrorLocal($"[Create] Source '{sourceUrl}' was not found at the requested revision, or is no longer available. Verify the source path and revision.");
                return false;
            }
            catch (Exception ex)
            {
                LogErrorLocal($"[Create] Failed: {ex.Message}");
                return false;
            }
        }

        private static void OpenDiffFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("Diff file not found.", filePath);

            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            bool isMacOS = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

            if (isWindows)
            {
                Process process;
                try
                {
                    process = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException("Could not open the diff file with the system-associated application.", ex);
                }

                using (process)
                {
                    if (process != null) return;
                }

                throw new InvalidOperationException("No application is associated with the diff file.");
            }

            // macOS / Linux: UseShellExecute often fails in .NET Core — fall back to open/xdg-open.
            try
            {
                using Process process = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
                if (process != null) return;
            }
            catch
            {
                // fall through to the platform opener
            }

            string opener = isMacOS ? "open" : "xdg-open";
            string escapedPath = filePath.Replace("\"", "\\\"");

            using Process openerProcess = Process.Start(new ProcessStartInfo
            {
                FileName = opener,
                Arguments = $"\"{escapedPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (openerProcess == null)
                throw new InvalidOperationException($"Could not open the diff file via '{opener}'.");
        }

        private static string GetSelectedDropdownValue(TMP_Dropdown dropdown)
        {
            if (dropdown == null || dropdown.options == null || dropdown.options.Count == 0) return null;
            if (dropdown.value < 0 || dropdown.value >= dropdown.options.Count) return null;
            return dropdown.options[dropdown.value].text;
        }

        public static async Task<SvnStats> GetStatsAsync(string workingDir, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                throw new ArgumentException("Working directory is empty.", nameof(workingDir));

            string output = await SvnRunner.RunAsync(
                "status --xml --non-interactive",
                workingDir,
                false,
                token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            var stats = new SvnStats();
            if (string.IsNullOrWhiteSpace(output))
                return stats;

            XDocument document;
            try
            {
                document = ParseXmlSafe(output);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException("SVN status returned invalid XML.", ex);
            }

            foreach (XElement entry in document.Descendants("entry"))
            {
                XElement wcStatus = entry.Element("wc-status");
                if (wcStatus == null)
                    continue;

                string item = ((string)wcStatus.Attribute("item") ?? string.Empty).Trim();
                string props = ((string)wcStatus.Attribute("props") ?? string.Empty).Trim();
                bool treeConflicted = string.Equals(
                    (string)wcStatus.Attribute("tree-conflicted"),
                    "true",
                    StringComparison.OrdinalIgnoreCase);

                if (treeConflicted ||
                    string.Equals(item, "conflicted", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(props, "conflicted", StringComparison.OrdinalIgnoreCase))
                {
                    stats.ConflictsCount++;
                }

                switch (item.ToLowerInvariant())
                {
                    case "modified":
                    case "obstructed":
                        stats.ModifiedCount++;
                        break;
                    case "added":
                        stats.AddedCount++;
                        break;
                    case "deleted":
                    case "missing":
                    case "incomplete":
                        stats.DeletedCount++;
                        break;
                    case "replaced":
                        stats.DeletedCount++;
                        stats.AddedCount++;
                        break;
                    case "unversioned":
                        stats.NewFilesCount++;
                        break;
                }

                if (string.Equals(props, "modified", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item, "modified", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(item, "obstructed", StringComparison.OrdinalIgnoreCase))
                {
                    stats.ModifiedCount++;
                }
            }

            return stats;
        }

        public static async Task<string> SwitchAsync(string workingDir, string targetUrl, bool ignoreAncestry, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                throw new ArgumentException("Working directory is empty.", nameof(workingDir));
            if (string.IsNullOrWhiteSpace(targetUrl))
                throw new ArgumentException("Target URL is empty.", nameof(targetUrl));

            string command = $"switch -q {QuoteSvnArg(targetUrl)} {QuoteSvnArg(workingDir)}";
            if (ignoreAncestry) command += " --ignore-ancestry";
            command += " --non-interactive";

            return await SvnRunner.RunAsync(command, workingDir, true, token).ConfigureAwait(false);
        }

        public static async Task<string> CopyAsync(string workingDir, string sourceUrl, string destUrl, string message, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(sourceUrl) || string.IsNullOrWhiteSpace(destUrl))
                throw new ArgumentException("Source and destination URLs are required.");

            string command = $"copy {QuoteSvnArg(sourceUrl)} {QuoteSvnArg(destUrl)} -m {QuoteSvnArg(message)} --parents --non-interactive";
            return await SvnRunner.RunAsync(command, workingDir, false, token).ConfigureAwait(false);
        }

        public static async Task<string> DeleteRemotePathAsync(string workingDir, string remoteUrl, string message, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(remoteUrl))
                throw new ArgumentException("Remote URL is empty.", nameof(remoteUrl));

            // Trailing '@' prevents a literal '@' in the URL from being parsed as a peg revision.
            string args = $"rm {QuoteSvnArg(remoteUrl + "@")} -m {QuoteSvnArg(message)} --non-interactive";
            return await SvnRunner.RunAsync(args, workingDir, false, token).ConfigureAwait(false);
        }

        public async Task<bool> SwitchToNameAsync(string name, bool isTag)
        {
            if (IsInactive())
                return false;

            if (string.IsNullOrWhiteSpace(name))
            {
                LogErrorLocal("[Switch] No branch/tag name was provided.");
                return false;
            }

            bool result = false;

            await RunWithOperationLockAsync(async token =>
            {
                LogInfo($"[Switch] Preparing: '{name}' ({(isTag ? "tag" : "branch")})");

                // === DEBUG Path Settings (możesz usunąć po sprawdzeniu) ===
                string workingDirDebug = GetWorkingDirSnapshot();
                var paths = GetPathSettings(workingDirDebug);
                if (paths != null)
                {
                    LogInfo($"[Switch DEBUG] RepoRoot   = {paths.RepoRootUrl}");
                    LogInfo($"[Switch DEBUG] Branches   = {paths.BranchesRepoPath}");
                    LogInfo($"[Switch DEBUG] Tags       = {paths.TagsRepoPath}");
                    LogInfo($"[Switch DEBUG] Trunk      = {paths.TrunkRepoPath}");
                    LogInfo($"[Switch DEBUG] WC Anchor  = '{paths.WcAnchorLocalPath}'");
                }
                else
                {
                    LogWarning("[Switch DEBUG] PathSettings = null (using defaults)");
                }

                SvnSwitchPlan plan = await SvnSwitchOperations.PrepareSwitchAsync(
                    svnManager, name, isTag, token).ConfigureAwait(false);

                if (!plan.Ok)
                {
                    LogErrorLocal($"[Switch] {plan.Message}");

                    if (plan.Report != null)
                    {
                        foreach (string i in plan.Report.Info) LogInfo($"[Switch] {i}");
                        foreach (string e in plan.Report.Errors) LogWarning($"[Switch] {e}");
                    }

                    LogWarning("[Switch] Fix Settings > Path Settings (Detect / WC anchor) and retry.");
                    return;
                }

                // === POPRAWKA: tylko JEDNO wywołanie Execute (wcześniej było dwa razy) ===
                result = await SvnSwitchOperations.ExecuteSwitchAsync(
                    svnManager, plan, token, LogInfo, autoShelve: true).ConfigureAwait(false);

                if (!result)
                {
                    LogErrorLocal("[Switch] Switch failed.");
                    return;
                }

                string workingDir = GetWorkingDirSnapshot();
                if (!string.IsNullOrWhiteSpace(workingDir))
                {
                    try
                    {
                        SvnStats stats = await GetStatsAsync(workingDir, token).ConfigureAwait(false);
                        if (stats.NewFilesCount > 0)
                            LogWarning("[Switch] Unversioned files are present. They are NOT shelved and will be preserved in place.");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* best-effort */ }
                }

                LogSuccess($"[Switch Complete] Now on '{plan.TargetRepoPath}'.");
                await svnManager.GetModule<SVNBar>().NotifyWorkingCopySwitchedAsync(svnManager.WorkingDir);

                if (plan.HasLocalChanges)
                    LogInfo("[Switch] If a shelf was created, restore your changes from the Shelves panel (unshelve).");

                SVNStatus.ClearLockCache();
                if (svnManager != null)
                    svnManager.DiskChangesDetected = true;

                token.ThrowIfCancellationRequested();

                if (svnManager != null && !svnManager.IsProcessing && !svnManager.IsUpdateRunning)
                {
                    try
                    {
                        await svnManager.RefreshStatus().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        LogWarning($"[Switch] Status refresh failed: {ex.Message}");
                    }
                }

                await RequestRefreshAsync(RefreshMode.MustRun, rerunIfActive: true).ConfigureAwait(false);
            }).ConfigureAwait(false);

            return result;
        }

        public async Task SwitchToSelectedBranch()
        {
            if (!IsReady()) { LogWarning("[Switch] SVN not ready."); return; }

            string name;
            try
            {
                name = await ReadOnMainAsync(
                    () => GetSelectedDropdownValue(svnUI?.BranchesDropdown),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (TimeoutException ex)
            {
                if (!IsInactive())
                    LogWarning($"[Switch] Could not read selected branch: {ex.Message}");
                return;
            }
            catch (Exception ex)
            {
                if (!IsInactive())
                    LogErrorLocal($"[Switch] Could not read selected branch: {ex.Message}");
                return;
            }

            if (!IsValidEntrySelection(name, "branches"))
            {
                LogErrorLocal("[Switch] Please select a valid branch.");
                return;
            }

            await SwitchToNameAsync(name, isTag: false).ConfigureAwait(false);
        }

        public async Task SwitchToSelectedTag()
        {
            if (!IsReady()) { LogWarning("[Switch] SVN not ready."); return; }

            string name;
            try
            {
                name = await ReadOnMainAsync(
                    () => GetSelectedDropdownValue(svnUI?.TagsDropdown),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (TimeoutException ex)
            {
                if (!IsInactive())
                    LogWarning($"[Switch] Could not read selected tag: {ex.Message}");
                return;
            }
            catch (Exception ex)
            {
                if (!IsInactive())
                    LogErrorLocal($"[Switch] Could not read selected tag: {ex.Message}");
                return;
            }

            if (!IsValidEntrySelection(name, "tags"))
            {
                LogErrorLocal("[Switch] Please select a valid tag.");
                return;
            }

            await SwitchToNameAsync(name, isTag: true).ConfigureAwait(false);
        }

        private SvnPathSettings GetPathSettings(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                return null;

            try
            {
                return SvnPathSettings.LoadFor(workingDir);
            }
            catch
            {
                return null;
            }
        }

        protected override TMP_Text GetConsole() => svnUI?.BranchTagConsoleText;
    }
}