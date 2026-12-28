using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
        private CancellationTokenSource _refreshCts;
        private CancellationTokenSource _operationCts;
        private readonly SemaphoreSlim _operationLock = new(1, 1);
        private int _disposed;
        private int _activeOperationCalls;
        private int _operationLockDisposed;
        private bool _hasLoadedBranchEntries;
        private bool _hasLoadedTagEntries;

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
                    LogInfo("<color=#8B0000>>Cancellation requested...</color>");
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
                        LogInfo("<color=#8B0000>>Another branch/tag operation is already in progress.</color>");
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
                        LogInfo("<color=#8B0000>>Operation cancelled.</color>");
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
            _ = tcs.Task.ContinueWith(
                t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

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

            Task completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs, dispatchToken)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (completed != tcs.Task)
            {
                timeoutCts.Cancel();
                throw new TimeoutException("Unity main-thread dispatcher did not return the requested UI value.");
            }

            timeoutCts.Cancel();
            return await tcs.Task.ConfigureAwait(false);
        }

        private void OnProjectChangedHandler(SVNProject project)
        {
            if (IsInactive()) return;

            CancelOperation();

            var refreshCts = new CancellationTokenSource();
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, refreshCts));

            lock (_deleteConfirmationLock)
            {
                _lastDeleteBranchClickTime = DateTime.MinValue;
                _lastDeleteTagClickTime = DateTime.MinValue;
                _pendingDeleteBranchName = null;
                _pendingDeleteTagName = null;
                _pendingDeleteBranchWorkingDir = null;
                _pendingDeleteTagWorkingDir = null;
            }

            lock (_entryCacheLock)
            {
                _knownBranchEntries.Clear();
                _knownTagEntries.Clear();
                _hasLoadedBranchEntries = false;
                _hasLoadedTagEntries = false;
            }

            InvalidateRepoRootCache();

            PostToMainThread(() =>
            {
                if (IsInactive()) return;
                UpdateDropdown(svnUI?.BranchesDropdown, Array.Empty<string>(), "Loading...", false);
                UpdateDropdown(svnUI?.TagsDropdown, Array.Empty<string>(), "Loading...", false);
            });

            _ = RefreshOnProjectLoadedAsync(refreshCts);
        }

        private async Task RefreshOnProjectLoadedAsync(CancellationTokenSource refreshCts)
        {
            CancellationToken token = refreshCts.Token;
            try
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                if (IsInactive() || !IsCurrentRefresh(refreshCts)) return;
                await RefreshUnifiedList(refreshCts).ConfigureAwait(false);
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
            string workingDir = GetWorkingDirSnapshot();
            if (string.IsNullOrWhiteSpace(workingDir) || svnManager == null || IsInactive())
                return null;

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

            lock (_repoRootCacheLock)
            {
                if (IsInactive() || !IsSameWorkingCopy(workingDir))
                    return null;

                if (!string.IsNullOrWhiteSpace(_cachedRepoRoot) &&
                    string.Equals(_cachedRepoRootWorkingDir, normalizedWorkingDir, StringComparison.OrdinalIgnoreCase))
                {
                    return _cachedRepoRoot;
                }

                _cachedRepoRoot = null;
                _cachedRepoRootWorkingDir = null;

                try
                {
                    string root = svnManager.GetRepoRoot()?.Trim().TrimEnd('/');
                    if (string.IsNullOrWhiteSpace(root) ||
                        !IsSameWorkingCopy(workingDir) ||
                        IsInactive())
                    {
                        return null;
                    }

                    _cachedRepoRoot = root;
                    _cachedRepoRootWorkingDir = normalizedWorkingDir;
                    return root;
                }
                catch (Exception ex)
                {
                    if (!IsInactive())
                        LogWarning($"[SVNBranchTag] GetRepoRoot failed: {ex.Message}");
                    return null;
                }
            }
        }

        private static async Task<string[]> GetRepoListAsync(string url, string workingDir, bool isBranches, CancellationToken token)
        {
            if (SVNLogBridge.IsShuttingDown) return Array.Empty<string>();

            string output;
            try
            {
                output = await SvnRunner.RunAsync($"list --xml --non-interactive {QuoteSvnArg(url)}", workingDir, false, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsSvnPathNotFoundError(ex) && Directory.Exists(workingDir))
            {
                return Array.Empty<string>();
            }

            if (string.IsNullOrWhiteSpace(output)) return Array.Empty<string>();

            XDocument document;
            try { document = ParseXmlSafe(output); }
            catch (Exception ex) { throw new InvalidDataException("SVN list returned invalid XML.", ex); }

            return document.Root?
                .Descendants("entry")
                .Where(e => string.Equals((string)e.Attribute("kind"), "dir", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Element("name")?.Value?.TrimEnd('/'))
                .Where(n => !string.IsNullOrEmpty(n))
                .Select(n => isBranches && string.Equals(n, "trunk", StringComparison.Ordinal) ? "branches/trunk" : n)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n, StringComparer.Ordinal)
                .ToArray() ?? Array.Empty<string>();
        }

        public async Task RefreshIfEmpty()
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
                await RefreshUnifiedList().ConfigureAwait(false);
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
                if (subFolder == "branches")
                    return !_hasLoadedBranchEntries || _knownBranchEntries.Count == 0;

                if (subFolder == "tags")
                    return !_hasLoadedTagEntries || _knownTagEntries.Count == 0;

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

        public Task RefreshUnifiedList() => RefreshUnifiedList(null);

        private async Task RefreshUnifiedList(CancellationTokenSource existingCts)
        {
            if (IsInactive()) return;
            if (svnUI?.BranchesDropdown == null && svnUI?.TagsDropdown == null) return;

            CancellationTokenSource newCts = existingCts ?? new CancellationTokenSource();
            if (existingCts == null)
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, newCts));

            CancellationToken token = newCts.Token;
            string workingDir = GetWorkingDirSnapshot();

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

                LogInfo("[Refresh] Syncing lists with server...");

                string branchesUrl = BuildRepositoryUrl(repoRoot, "branches");
                string tagsUrl = BuildRepositoryUrl(repoRoot, "tags");

                Task<string[]> branchesTask = GetRepoListAsync(branchesUrl, workingDir, true, token);
                Task<string[]> tagsTask = GetRepoListAsync(tagsUrl, workingDir, false, token);
                await Task.WhenAll(branchesTask, tagsTask).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                if (!IsCurrentRefresh(newCts) || !IsSameWorkingCopy(workingDir)) return;

                string currentUrl = null;
                try { currentUrl = await SvnRunner.GetRepoUrlAsync(workingDir, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { LogWarning($"[Refresh] Could not determine current URL: {ex.Message}"); }

                token.ThrowIfCancellationRequested();
                if (!IsCurrentRefresh(newCts) || !IsSameWorkingCopy(workingDir)) return;

                string[] branches = await branchesTask.ConfigureAwait(false);
                string[] tags = await tagsTask.ConfigureAwait(false);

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

                string currentBranch = GetCurrentBranchSelection(currentUrl, repoRoot);
                string currentTag = GetCurrentTagSelection(currentUrl, repoRoot);
                string sourceRelativePath = GetRelativePathFromUrl(currentUrl, repoRoot);

                PostToMainThread(() =>
                {
                    if (!IsCurrentRefresh(newCts)) return;

                    UpdateDropdown(svnUI?.BranchesDropdown, branches, "No branches", true, currentBranch);
                    UpdateDropdown(svnUI?.TagsDropdown, tags, "No tags", false, currentTag);

                    if (svnUI?.BranchSourcePathInput != null && !string.IsNullOrWhiteSpace(sourceRelativePath))
                        svnUI.BranchSourcePathInput.SetTextWithoutNotify(sourceRelativePath);
                });

                if (IsCurrentRefresh(newCts))
                    LogSuccess("[Refresh Complete] UI synchronized.");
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

                string msg = ex.Message ?? "";
                if (msg.Contains("Permission denied") || msg.Contains("publickey") || msg.Contains("E170013"))
                    LogWarning("[Refresh] SSH connection failed. Check your key.");
                else
                    LogErrorLocal($"[Refresh Error] {msg}");

                PostToMainThread(() =>
                {
                    if (!IsCurrentRefresh(newCts)) return;
                    UpdateDropdown(svnUI?.BranchesDropdown, Array.Empty<string>(), "Error", false);
                    UpdateDropdown(svnUI?.TagsDropdown, Array.Empty<string>(), "Error", false);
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
                (svnUI?.TypeSelector?.value == 0) ? "branches" : "tags",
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

            await RefreshUnifiedList().ConfigureAwait(false);
        }

        private async Task CreateBranchFromSelectedCore(CancellationToken token)
        {
            (string newName, string subFolder, string selected, string revision) = await ReadOnMainAsync(() =>
            {
                string sub = (svnUI?.TypeSelector?.value == 0) ? "branches" : "tags";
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

            await RefreshUnifiedList().ConfigureAwait(false);
        }

        private async Task ExecuteUnifiedSwitch(string targetName, string subFolder, CancellationToken token)
        {
            string workingDir = GetWorkingDirSnapshot();
            if (!IsReady() || !IsSameWorkingCopy(workingDir))
            {
                LogWarning("[Switch] SVN working copy is not ready.");
                return;
            }

            bool userRequestedIgnoreAncestry = await ReadOnMainAsync(
                () => svnUI?.IgnoreAncestryToggle != null && svnUI.IgnoreAncestryToggle.isOn,
                token).ConfigureAwait(false);

            string repoRoot = EnsureRepoRoot();
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                LogErrorLocal("[Switch] Repository root is missing.");
                return;
            }

            string targetUrl;
            try { targetUrl = BuildSelectedEntryUrl(repoRoot, subFolder, targetName); }
            catch (ArgumentException ex)
            {
                LogErrorLocal($"[Switch] {ex.Message}");
                return;
            }

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            string currentUrl = await SvnRunner.GetRepoUrlAsync(workingDir, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(currentUrl))
            {
                LogErrorLocal("[Switch] Could not determine current SVN URL.");
                return;
            }

            if (IsSameOrDescendantUrl(currentUrl, targetUrl))
            {
                LogWarning($"[Switch] The working copy is already on '{targetName}' or inside that branch/tag.");
                return;
            }

            if (!IsUrlInsideRepository(targetUrl, repoRoot))
            {
                LogErrorLocal("[Switch] Target URL is outside the current repository.");
                return;
            }

            LogInfo($"[Switch] Current URL: {currentUrl}");
            LogInfo($"[Switch] Target URL:  {targetUrl}");

            SvnStats stats = await GetStatsAsync(workingDir, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (stats.ConflictsCount > 0)
            {
                LogErrorLocal("[Switch] Working copy contains conflicts. Resolve them before switching.");
                return;
            }

            bool hasVersionedChanges = stats.ModifiedCount > 0 || stats.AddedCount > 0 || stats.DeletedCount > 0;
            string shelfName = null;

            if (hasVersionedChanges)
            {
                string currentBranchName = GetBranchNameFromUrl(currentUrl, repoRoot);
                shelfName = $"AutoSwitch_{GetSafeShelfName(currentBranchName)}_To_{GetSafeShelfName(targetName)}_{DateTime.Now:yyyyMMdd_HHmmss}";

                LogWarning("[Switch] Local changes detected – creating automatic shelf...");
                var shelve = svnManager?.GetModule<SVNShelve>();
                if (shelve == null)
                {
                    LogErrorLocal("[Switch] Shelve module unavailable.");
                    return;
                }

                bool shelveOk = await shelve.Shelve(shelfName, requireCleanWorkingCopy: false).ConfigureAwait(false);
                if (!shelveOk)
                {
                    LogErrorLocal("[Switch] Failed to shelve local changes.");
                    return;
                }

                LogSuccess($"[Switch] Local changes saved as: {shelfName}");

                SvnStats afterShelve = await GetStatsAsync(workingDir, token).ConfigureAwait(false);
                if (afterShelve.ConflictsCount > 0 ||
                    afterShelve.ModifiedCount > 0 || afterShelve.AddedCount > 0 || afterShelve.DeletedCount > 0)
                {
                    LogErrorLocal("[Switch] Working copy still not clean after shelve. Aborting.");
                    return;
                }
            }

            if (stats.NewFilesCount > 0)
                LogWarning("[Switch] Unversioned files are present. They are NOT shelved and will be preserved in place.");

            if (userRequestedIgnoreAncestry)
                LogWarning("[Switch] Ignore Ancestry is enabled. SVN ancestry validation will be skipped.");

            LogInfo($"[Switch] Switching to '{targetName}'...");

            try
            {
                await SwitchAsync(workingDir, targetUrl, userRequestedIgnoreAncestry, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                string msg = ex.Message ?? "";

                if (msg.Contains("E195012") && !userRequestedIgnoreAncestry)
                {
                    LogErrorLocal("[Switch] SVN rejected the switch: target does not share the expected working-copy ancestry (E195012).");

                    try
                    {
                        string ancestryInfo = await DiagnoseAncestryAsync(targetUrl, workingDir, token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(ancestryInfo))
                            LogWarning($"[Switch] Ancestry: {ancestryInfo}");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception diagEx)
                    {
                        LogWarning($"[Switch] Ancestry diagnosis failed: {diagEx.Message}");
                    }

                    if (AutoRetryIgnoreAncestry)
                    {
                        LogWarning("[Switch] AutoRetryIgnoreAncestry enabled – retrying with --ignore-ancestry (merge-tracking limited).");
                        try
                        {
                            await SwitchAsync(workingDir, targetUrl, true, token).ConfigureAwait(false);
                            LogWarning($"<color=#FFAA00>[Switch] Switched with --ignore-ancestry. Future merges between '{targetName}' and trunk may not auto-detect common revisions.</color>");
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception retryEx)
                        {
                            LogErrorLocal($"[Switch] FAILED even with --ignore-ancestry: {retryEx.Message}");
                            ReportSwitchFailureWithShelfInfo(shelfName, retryEx.Message);
                            await SafeCleanupAfterFailedSwitch(workingDir, token).ConfigureAwait(false);
                            return;
                        }
                    }
                    else
                    {
                        LogWarning("[Switch] No automatic retry. Enable Ignore Ancestry only when you intentionally want to bypass this check.");
                        ReportSwitchFailureWithShelfInfo(shelfName, msg);
                        await SafeCleanupAfterFailedSwitch(workingDir, token).ConfigureAwait(false);
                        return;
                    }
                }
                else
                {
                    LogErrorLocal($"[Switch] FAILED: {msg}");
                    ReportSwitchFailureWithShelfInfo(shelfName, msg);
                    await SafeCleanupAfterFailedSwitch(workingDir, token).ConfigureAwait(false);
                    return;
                }
            }

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            SVNStatus.ClearLockCache();
            LogSuccess($"[Switch] Successfully switched to '{targetName}'.");

            if (!string.IsNullOrWhiteSpace(shelfName))
            {
                LogInfo($"[Switch] Previous changes were shelved as: {shelfName}");
                LogInfo("[Switch] Restore them manually from the Shelves panel.");
            }

            var bar = svnManager?.GetModule<SVNBar>();
            if (bar != null) await bar.ShowProjectInfo(null, workingDir).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (!IsSameWorkingCopy(workingDir)) throw new OperationCanceledException(token);

            if (svnManager != null)
                await svnManager.RefreshStatus().ConfigureAwait(false);

            await RefreshUnifiedList().ConfigureAwait(false);
        }

        private async Task<string> DiagnoseAncestryAsync(string branchUrl, string workingDir, CancellationToken token)
        {
            try
            {
                string xml = await SvnRunner.RunAsync(
                    $"log {QuoteSvnArg(branchUrl)} --stop-on-copy --limit 1 -r 0:HEAD --verbose --xml --non-interactive",
                    workingDir, false, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(xml)) return "No log entries were returned.";

                var doc = ParseXmlSafe(xml);
                var entry = doc.Descendants("logentry").FirstOrDefault();
                if (entry == null) return "No log entries were found.";

                var pathEl = entry.Elements("paths").Elements("path")
                    .FirstOrDefault(p => !string.IsNullOrWhiteSpace((string)p.Attribute("copyfrom-path")));

                string action = (string)pathEl?.Attribute("action") ?? "?";
                string copyFrom = (string)pathEl?.Attribute("copyfrom-path");
                string copyRev = (string)pathEl?.Attribute("copyfrom-rev");

                if (!string.IsNullOrEmpty(copyFrom))
                    return $"Created via {action} from '{copyFrom}' @ r{copyRev}.";

                return "No copy-from history was found in the branch's first log entry.";
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return "Ancestry analysis unavailable (log query failed).";
            }
        }

        private void ReportSwitchFailureWithShelfInfo(string shelfName, string errorMessage)
        {
            if (!string.IsNullOrWhiteSpace(shelfName))
            {
                LogWarning($"<color=#FFFF00><b>[Switch] Your local changes are SAFE in shelf: {shelfName}</b></color>");
                LogWarning("[Switch] Restore them from the Shelves panel (unshelve) and try switching again.");
            }

            if (!string.IsNullOrEmpty(errorMessage) && errorMessage.Contains("E195012"))
            {
                LogWarning("[Switch] E195012: branch has no common ancestry with working copy. " +
                           "For production branches, always create via: svn copy ^/trunk ^/branches/<name>");
            }
        }

        private async Task SafeCleanupAfterFailedSwitch(string workingDir, CancellationToken token)
        {
            try
            {
                await SvnRunner.RunAsync("cleanup --non-interactive", workingDir, true, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }

            try
            {
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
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
                () => ClearDeleteConfirmation(subFolder, selected, workingDir));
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
            await DeleteRemotePathAsync(workingDir, targetUrl, msg, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            LogSuccess($"[Delete] Deleted {targetRelativePath}.");
            await RefreshUnifiedList().ConfigureAwait(false);
        }

        private bool ConfirmDelete(ref DateTime lastClickTime, ref string pendingName, ref string pendingWorkingDir, string name, string workingDir)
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
                LogWarning($"<b>[Double Click Required]</b> Click Delete again within 3 seconds to permanently delete: <color=red>{name}</color>");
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
            LogInfo($"<color=#55FF55>+{added}</color>  <color=#FFFF55>~{modified}</color>  <color=#FF9900>-{deleted}</color>");
        }

        public Task ShowDetailsForSelected() => RunWithOperationLockAsync(ShowDetailsForSelectedCore);

        private async Task ShowDetailsForSelectedCore(CancellationToken token)
        {
            (string subFolder, string selected) = await ReadOnMainAsync(() =>
            {
                string sub = (svnUI?.TypeSelector?.value == 0) ? "branches" : "tags";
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

        private static string GetSafeShelfName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "unnamed";
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
            string safe = sb.ToString().Trim('_');
            return string.IsNullOrEmpty(safe) ? "unnamed" : safe;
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

            string upper = value.ToUpperInvariant();
            if (upper is "CON" or "PRN" or "AUX" or "NUL" ||
                upper.StartsWith("COM") && upper.Length == 4 && char.IsDigit(upper[3]) ||
                upper.StartsWith("LPT") && upper.Length == 4 && char.IsDigit(upper[3]))
            {
                throw new ArgumentException($"'{value}' is a reserved name and cannot be used.");
            }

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

                segments[i] = segment;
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

        private static string NormalizePercentEncoding(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('%') < 0)
                return value;

            var result = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] == '%' && i + 2 < value.Length)
                {
                    result.Append('%');
                    result.Append(char.ToUpperInvariant(value[i + 1]));
                    result.Append(char.ToUpperInvariant(value[i + 2]));
                    i += 2;
                }
                else
                {
                    result.Append(value[i]);
                }
            }
            return result.ToString();
        }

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

        private static bool IsSvnPathNotFoundError(Exception exception) => HasSvnErrorCode(exception, "E160013");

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
                await SvnRunner.RunAsync($"info {QuoteSvnArg($"{targetUrl}@")} --non-interactive", workingDir, false, token)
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

            bool isLinux = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux);
            bool isMacOS = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX);

            try
            {
                using (Process process = Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true }))
                {
                    if (process != null)
                        return;
                }

                throw new InvalidOperationException("No application was associated with the diff file.");
            }
            catch when (isLinux || isMacOS)
            {
            }

            if (!isLinux && !isMacOS)
                throw new InvalidOperationException("Could not open the diff file with the system-associated application.");

            string opener = isLinux ? "xdg-open" : "open";
            string escapedPath = filePath.Replace("\"", "\\\"");

            using (Process openerProcess = Process.Start(new ProcessStartInfo
            {
                FileName = opener,
                Arguments = $"\"{escapedPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            }))
            {
            }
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

            string command = $"switch {QuoteSvnArg(targetUrl)} {QuoteSvnArg(workingDir)}";
            if (ignoreAncestry) command += " --ignore-ancestry";
            command += " --non-interactive";

            return await SvnRunner.RunAsync(command, workingDir, true, token).ConfigureAwait(false);
        }

        public static async Task<string> CopyAsync(string workingDir, string sourceUrl, string destUrl, string message, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(sourceUrl) || string.IsNullOrWhiteSpace(destUrl))
                throw new ArgumentException("Source and destination URLs are required.");

            string command = $"copy {QuoteSvnArg(sourceUrl)} {QuoteSvnArg(destUrl)} -m {QuoteSvnArg(message)} --non-interactive";
            return await SvnRunner.RunAsync(command, workingDir, false, token).ConfigureAwait(false);
        }

        public static async Task<string> DeleteRemotePathAsync(string workingDir, string remoteUrl, string message, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(remoteUrl))
                throw new ArgumentException("Remote URL is empty.", nameof(remoteUrl));

            string args = $"rm {QuoteSvnArg(remoteUrl)} -m {QuoteSvnArg(message)} --non-interactive";
            return await SvnRunner.RunAsync(args, workingDir, false, token).ConfigureAwait(false);
        }

        public Task<bool> SwitchToNameAsync(string name, bool isTag)
        {
            if (IsInactive())
                return Task.FromResult(false);

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            Task lockTask = RunWithOperationLockAsync(async token =>
            {
                try
                {
                    LogInfo($"[Switch] Preparing: '{name}' ({(isTag ? "tag" : "branch")})");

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
                        tcs.TrySetResult(false);
                        return;
                    }

                    if (plan.HasLocalChanges)
                    {
                        string from = await SvnSwitchOperations.GetCurrentBranchLabelAsync(svnManager, token)
                            .ConfigureAwait(false);

                        string shelfName = $"AutoSwitch_{from}_To_{name}_{DateTime.Now:yyyyMMdd_HHmmss}";

                        LogWarning($"[Switch] Local changes detected – creating automatic shelf: {shelfName}");
                        LogInfo($"[Switch] Local changes saved as: {shelfName}");
                        LogWarning("[Switch] Unversioned files are present. They are NOT shelved and will be preserved in place.");
                    }

                    bool ok = await SvnSwitchOperations.ExecuteSwitchAsync(
                        svnManager, plan, token, LogInfo).ConfigureAwait(false);

                    if (ok)
                        LogSuccess($"[Switch Complete] Now on '{plan.TargetRepoPath}'.");
                    else
                        LogErrorLocal("[Switch] Switch failed.");

                    tcs.TrySetResult(ok);
                }
                catch (OperationCanceledException)
                {
                    LogWarning("[Switch] Cancelled by user.");
                    tcs.TrySetResult(false);
                }
                catch (Exception ex)
                {
                    LogErrorLocal($"[Switch Error] {ex.Message}");
                    tcs.TrySetResult(false);
                }
            });

            _ = lockTask.ContinueWith(
                _ => tcs.TrySetResult(false),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return tcs.Task;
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

        protected override TMP_Text GetConsole() => svnUI?.BranchTagConsoleText;
    }
}