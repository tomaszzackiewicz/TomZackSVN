using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNRevert : SVNBase, IDisposable
    {
        private float _lastRevertAllClickTime = -10f;
        private float _lastRevertSingleClickTime = -10f;
        private string _lastRevertSingleTarget;

        private string _lastRevertSelectedSignature;
        private float _lastRevertSelectedClickTime = -10f;

        private CancellationTokenSource _revertCts;
        private readonly SemaphoreSlim _operationLock = new SemaphoreSlim(1, 1);
        private const int CleanupTimeoutSeconds = 30;
        private int _disposed;
        private int _activeOperations;

        private static readonly HashSet<string> RevertableStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "M", "A", "D", "R", "!", "C", "~" };

        public SVNRevert(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        private void LogToConsole(string msg)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrWhiteSpace(msg)) return;
            PostToMainThread(() =>
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine(msg);
            });
        }

        private bool ConfirmAction(float currentTime, ref float lastClickTime, string warningMessage, bool calledFromMainThread)
        {
            if (!calledFromMainThread)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogWarning("[SVN Revert] Confirmation must be triggered from UI (main thread). Operation denied.");
                return false;
            }
            const float ConfirmationWindow = 5f;
            const float MinDoubleClickDelay = 0.30f;
            float elapsed = currentTime - lastClickTime;
            if (elapsed > ConfirmationWindow || lastClickTime < 0f)
            {
                lastClickTime = currentTime;
                LogToConsole(warningMessage);
                return false;
            }
            if (elapsed < MinDoubleClickDelay)
            {
                lastClickTime = currentTime;
                LogToConsole("<color=#FFAA00><b>[Revert]</b></color> Confirmation too fast — press once again.");
                return false;
            }
            lastClickTime = -10f;
            return true;
        }

        private async Task<bool> CleanupWorkingCopyAsync(string root, CancellationToken token)
        {
            LogToConsole("<b>[Cleanup]</b> Checking working copy locks...");
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(CleanupTimeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);
            try
            {
                await SvnRunner.RunAsync("cleanup", root, false, linkedCts.Token).ConfigureAwait(false);
                LogToConsole("<color=green>[Cleanup]</color> Working copy is clean.");
                return true;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
            {
                LogToConsole("<color=#FF4444>[Cleanup]</color> Timed out (30s). Aborting operation for safety.");
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogToConsole($"<color=#FF4444>[Cleanup]</color> Failed: {EscapeForTMP(ex.Message)}\nOperation aborted for safety (nothing was reverted).");
                return false;
            }
        }

        private bool TryGetRelativePath(string root, string path, out string relativePath)
        {
            relativePath = null;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
            string normRoot = Path.GetFullPath(root.Trim()).Replace('\\', '/').TrimEnd('/');
            string normInput = path.Replace('\\', '/').Trim();
            try
            {
                string absolutePath = Path.IsPathRooted(normInput)
                    ? Path.GetFullPath(normInput)
                    : Path.GetFullPath(Path.Combine(normRoot, normInput));
                absolutePath = absolutePath.Replace('\\', '/').TrimEnd('/');
                if (absolutePath.Equals(normRoot, StringComparison.OrdinalIgnoreCase)) { relativePath = "."; return true; }
                string prefix = normRoot + "/";
                if (!absolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                relativePath = absolutePath.Substring(prefix.Length).Replace('\\', '/').Trim('/');
                return !string.IsNullOrWhiteSpace(relativePath);
            }
            catch { return false; }
        }

        private string NormalizeRelative(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            if (path == ".") return ".";
            string v = path.Replace('\\', '/').Trim().Trim('/');
            if (string.IsNullOrWhiteSpace(v)) return null;
            if (v.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(p => p == "..")) return null;
            return string.Join("/", v.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }

        private bool IsRevertable(string status) => !string.IsNullOrWhiteSpace(status) && RevertableStatuses.Contains(status);

        private void ClearOperationToken(CancellationTokenSource localCts)
        {
            if (localCts == null) return;
            Interlocked.CompareExchange(ref _revertCts, null, localCts);
            SVNShared.CancelAndDisposeLater(localCts);
        }

        private async Task<Dictionary<string, SVNStatus.SvnChangeInfo>> GetFreshStatusAsync(string root, CancellationToken token)
        {
            var dict = await SVNStatus.GetChangesDictionaryAsync(root, expandUnversioned: true, cancellationToken: token).ConfigureAwait(false);
            return dict ?? new Dictionary<string, SVNStatus.SvnChangeInfo>(StringComparer.OrdinalIgnoreCase);
        }

        private async Task RevertTargetsAsync(string root, List<string> targets, CancellationToken token)
        {
            if (targets == null || targets.Count == 0) return;

            var ordered = targets
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(p => p == "." ? -1 : p.Count(c => c == '/'))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            const int chunkSize = 500;
            int chunkCount = (int)Math.Ceiling(ordered.Count / (double)chunkSize);
            for (int c = 0; c < chunkCount; c++)
            {
                token.ThrowIfCancellationRequested();
                var chunk = ordered.Skip(c * chunkSize).Take(chunkSize).ToList();
                string tempFile = Path.Combine(Path.GetTempPath(), $"svn_revert_{Guid.NewGuid():N}.txt");
                try
                {
                    await Task.Run(() => File.WriteAllLines(tempFile, chunk, new UTF8Encoding(false)), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    await SvnRunner.RunAsync(new[] { "revert", "--depth", "empty", "--targets", tempFile }, root, false, token).ConfigureAwait(false);
                }
                finally
                {
                    try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
                }
            }
        }

        private async Task RefreshAfterRevertAsync()
        {
            var manager = svnManager;
            if (manager == null) return;
            try
            {
                manager.DiskChangesDetected = true;
                await manager.RefreshStatus(force: true).ConfigureAwait(false);
            }
            catch (Exception ex) { LogToConsole($"<color=#FFAA00>[Revert] Refresh failed: {EscapeForTMP(ex.Message)}</color>"); }
        }

        private List<string> BuildTargetsFromFresh(
            Dictionary<string, SVNStatus.SvnChangeInfo> fresh,
            HashSet<string> snapshotSet)
        {
            var leafSet = snapshotSet
                .Where(dir => !snapshotSet.Any(other =>
                    !string.Equals(other, dir, StringComparison.OrdinalIgnoreCase) &&
                    other.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var freshRels = fresh
                .Where(x => IsRevertable(x.Value.Status))
                .Select(x => NormalizeRelative(x.Key))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var initial = freshRels
                .Where(p => snapshotSet.Contains(p)
                    || leafSet.Any(dir => dir != "." && p.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var initialSet = new HashSet<string>(initial, StringComparer.OrdinalIgnoreCase);

            var result = new List<string>(initial);
            foreach (string ancestor in snapshotSet)
            {
                if (ancestor == ".") continue;
                if (!initialSet.Contains(ancestor)) continue;
                if (leafSet.Contains(ancestor)) continue;

                var descendants = freshRels
                    .Where(p => p.StartsWith(ancestor + "/", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (descendants.Count == 0) continue;
                if (descendants.Any(d => !initialSet.Contains(d)))
                {
                    result.RemoveAll(p => string.Equals(p, ancestor, StringComparison.OrdinalIgnoreCase));
                }
            }

            return result
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p == "." ? -1 : p.Count(c => c == '/'))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async void RevertAll()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            bool entryIsMainThread = UnityMainThreadDispatcher.IsMainThread;
            float clickTime = Time.unscaledTime;
            if (!ConfirmAction(clickTime, ref _lastRevertAllClickTime,
                "<color=#FFAA00><b>[Revert All]</b></color> This will discard <b>ALL local changes</b>!\n" +
                "Press the button again within <b>5 seconds</b> to confirm.", entryIsMainThread))
                return;

            Interlocked.Increment(ref _activeOperations);
            bool hasLock = false;
            bool ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                if (Volatile.Read(ref _disposed) == 1) return;

                try { hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }

                if (!hasLock)
                {
                    LogToConsole("<color=#FFAA00><b>[Revert All]</b> Another revert operation is already in progress.</color>");
                    return;
                }

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    LogToConsole("<color=#FFAA00>Error:</color> Working directory does not exist.");
                    return;
                }

                ownsProcessing = true;
                IsProcessing = true;
                localCts = new CancellationTokenSource();
                var prevCts = Interlocked.Exchange(ref _revertCts, localCts);
                if (prevCts != null && !ReferenceEquals(prevCts, localCts))
                    SVNShared.CancelAndDisposeLater(prevCts);
                CancellationToken token = localCts.Token;

                var opStart = DateTime.UtcNow;
                LogToConsole("<b>[Revert All]</b> Starting revert of all changes...");

                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;
                token.ThrowIfCancellationRequested();

                var fresh = await GetFreshStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var targets = fresh
                    .Where(x => IsRevertable(x.Value.Status))
                    .Select(x => NormalizeRelative(x.Key))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p == "." ? -1 : p.Count(c => c == '/'))
                    .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (targets.Count == 0)
                {
                    LogToConsole("<color=green><b>[Revert All]</b> Nothing to revert.</color>");
                    return;
                }

                LogToConsole($"<b>[Revert All]</b> Reverting {targets.Count} item(s)...");
                await RevertTargetsAsync(root, targets, token).ConfigureAwait(false);
                await RefreshAfterRevertAsync().ConfigureAwait(false);

                var durationMs = (long)(DateTime.UtcNow - opStart).TotalMilliseconds;
                LogToConsole($"<color=green><b>[Revert All]</b> Completed. durationMs={durationMs}</color>");
            }
            catch (OperationCanceledException)
            {
                LogToConsole("<color=#8B0000><b>[Revert All]</b> Cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToConsole($"<color=#FFAA00><b>[Revert All]</b> Failed:</color> {EscapeForTMP(ex.Message)}");
                await RefreshAfterRevertAsync().ConfigureAwait(false);
            }
            finally
            {
                ClearOperationToken(localCts);
                if (ownsProcessing) IsProcessing = false;
                if (hasLock)
                {
                    try { _operationLock.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
                if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) == 1)
                {
                    try { _operationLock.Dispose(); } catch { }
                }
            }
        }

        public async void RevertSelected()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            bool entryIsMainThread = UnityMainThreadDispatcher.IsMainThread;
            if (!entryIsMainThread)
            {
                SVNLogBridge.LogWarning("[SVN Revert] Confirmation must be triggered from UI (main thread). Operation denied.");
                return;
            }

            var statusModule = svnManager?.GetModule<SVNStatus>();
            var data = statusModule?.GetCurrentData();
            if (data == null || data.Count == 0)
            {
                LogToConsole("<color=#FFAA00>No changes to revert.</color>");
                return;
            }

            bool allIgnored = data.All(e => e == null || e.Status == "I");
            if (allIgnored)
            {
                LogToConsole("<color=#FFAA00>[Revert] You are in Ignored view. Switch to Modified view to revert items.</color>");
                return;
            }

            var snapshotAll = data
                .Where(e => e != null && e.IsChecked && !string.IsNullOrWhiteSpace(e.FullPath))
                .Select(e => (FullPath: e.FullPath, Name: e.Name ?? e.FullPath, Status: e.Status ?? ""))
                .ToList();

            if (snapshotAll.Count == 0)
            {
                LogToConsole("<color=#FFAA00>No items selected. Check items in change tree.</color>");
                return;
            }

            string rootForSig = svnManager?.WorkingDir;
            var sigRels = snapshotAll
                .Select(s =>
                {
                    if (string.Equals(s.FullPath, ".svn-root", StringComparison.Ordinal)) return ".";
                    return TryGetRelativePath(rootForSig, s.FullPath, out string r) ? NormalizeRelative(r) : null;
                })
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
                .ToList();
            string signature = string.Join("|", sigRels);

            if (!string.Equals(signature, _lastRevertSelectedSignature, StringComparison.OrdinalIgnoreCase))
            {
                _lastRevertSelectedSignature = signature;
                _lastRevertSelectedClickTime = -10f;
            }

            Interlocked.Increment(ref _activeOperations);
            bool hasLock = false;
            bool ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                string previewRoot = svnManager?.WorkingDir;
                List<string> previewTargets = null;
                int previewUnversioned = 0;
                int previewIgnored = 0;
                if (!string.IsNullOrWhiteSpace(previewRoot) && Directory.Exists(previewRoot))
                {
                    try
                    {
                        using var previewCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        var previewFresh = await GetFreshStatusAsync(previewRoot, previewCts.Token).ConfigureAwait(false);
                        var previewSet = new HashSet<string>(sigRels, StringComparer.OrdinalIgnoreCase);
                        previewTargets = BuildTargetsFromFresh(previewFresh, previewSet);

                        var normalizedFresh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in previewFresh)
                        {
                            string normKey = NormalizeRelative(kv.Key);
                            if (!string.IsNullOrWhiteSpace(normKey))
                                normalizedFresh[normKey] = kv.Value.Status ?? string.Empty;
                        }

                        foreach (string rel in sigRels)
                        {
                            if (normalizedFresh.TryGetValue(rel, out string st))
                            {
                                if (st == "?") previewUnversioned++;
                                else if (st == "I") previewIgnored++;
                            }
                        }
                    }
                    catch { previewTargets = null; }
                }

                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                int confirmCount = previewTargets != null ? previewTargets.Count : snapshotAll.Count;
                if (previewTargets != null && previewTargets.Count == 0)
                {
                    LogToConsole($"<color=#FFAA00><b>[Revert Selected]</b> Nothing to revert. Selected {snapshotAll.Count} item(s), but {previewUnversioned} are '?' (unversioned) and {previewIgnored} are ignored. '?' cannot be reverted - use Add to add them, or Delete to remove them.</color>");
                    return;
                }

                float clickTime = Time.unscaledTime;
                string confirmMsg = previewTargets != null
                    ? $"<color=#FFAA00><b>[Revert Selected]</b></color> This will discard <b>{confirmCount} revertable change(s)</b> out of {snapshotAll.Count} selected (including parent folders)!\nPress the button again within <b>5 seconds</b> to confirm."
                    : $"<color=#FFAA00><b>[Revert Selected]</b></color> This will discard <b>{snapshotAll.Count} selected change(s)</b>!\nPress the button again within <b>5 seconds</b> to confirm.";
                if (!ConfirmAction(clickTime, ref _lastRevertSelectedClickTime, confirmMsg, entryIsMainThread))
                    return;

                if (Volatile.Read(ref _disposed) == 1) return;

                try { hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }

                if (!hasLock)
                {
                    LogToConsole("<color=#FFAA00><b>[Revert Selected]</b> Another revert operation is already in progress.</color>");
                    return;
                }

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    LogToConsole("<color=#FFAA00>Working directory does not exist.</color>");
                    return;
                }

                ownsProcessing = true;
                IsProcessing = true;
                localCts = new CancellationTokenSource();
                var prevCts = Interlocked.Exchange(ref _revertCts, localCts);
                if (prevCts != null && !ReferenceEquals(prevCts, localCts))
                    SVNShared.CancelAndDisposeLater(prevCts);
                CancellationToken token = localCts.Token;

                var opStart = DateTime.UtcNow;
                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;
                token.ThrowIfCancellationRequested();

                var fresh = await GetFreshStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var snapshotSet = new HashSet<string>(sigRels, StringComparer.OrdinalIgnoreCase);
                var targets = BuildTargetsFromFresh(fresh, snapshotSet);

                if (targets.Count == 0)
                {
                    LogToConsole("<color=#FFAA00><b>[Revert Selected]</b> Selection is stale - nothing to revert. Files are already '?' or already reverted. Do Add Selected first if you want them back to 'A'.</color>");
                    return;
                }

                LogToConsole($"<b>[Revert Selected]</b> Reverting {targets.Count} selected item(s) (including parent folders)...");
                await RevertTargetsAsync(root, targets, token).ConfigureAwait(false);
                await RefreshAfterRevertAsync().ConfigureAwait(false);

                var durationMs = (long)(DateTime.UtcNow - opStart).TotalMilliseconds;
                LogToConsole($"<color=green><b>[Revert Selected]</b> Completed. durationMs={durationMs}</color>");
            }
            catch (OperationCanceledException)
            {
                LogToConsole("<color=#8B0000><b>[Revert Selected]</b> Cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToConsole($"<color=#FFAA00><b>[Revert Selected]</b> Failed:</color> {EscapeForTMP(ex.Message)}");
                await RefreshAfterRevertAsync().ConfigureAwait(false);
            }
            finally
            {
                ClearOperationToken(localCts);
                if (ownsProcessing) IsProcessing = false;
                if (hasLock)
                {
                    try { _operationLock.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
                if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) == 1)
                {
                    try { _operationLock.Dispose(); } catch { }
                }
            }
        }

        public async void RevertSingleItem(SvnTreeElement element)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (element == null)
            {
                LogToConsole("<color=#FFAA00>Cannot revert: item is null.</color>");
                return;
            }

            bool entryIsMainThread = UnityMainThreadDispatcher.IsMainThread;
            string elementName = element.Name;
            string elementFullPath = element.FullPath;
            string elementStatus = element.Status ?? "";

            if (!string.Equals(elementFullPath, _lastRevertSingleTarget, StringComparison.OrdinalIgnoreCase))
                _lastRevertSingleClickTime = -10f;
            _lastRevertSingleTarget = elementFullPath;

            float clickTime = Time.unscaledTime;
            if (!ConfirmAction(clickTime, ref _lastRevertSingleClickTime,
                $"<color=#FFAA00><b>[Revert]</b></color> Revert <b>{EscapeForTMP(elementName)}</b>?\n" +
                "Press the button again within <b>5 seconds</b> to confirm.", entryIsMainThread))
                return;

            Interlocked.Increment(ref _activeOperations);
            bool hasLock = false;
            bool ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                if (Volatile.Read(ref _disposed) == 1) return;

                try { hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }

                if (!hasLock)
                {
                    LogToConsole("<color=#FFAA00><b>[Revert]</b> Another revert operation is already in progress.</color>");
                    return;
                }

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    LogToConsole("<color=#FFAA00>Working directory not found.</color>");
                    return;
                }

                ownsProcessing = true;
                IsProcessing = true;
                localCts = new CancellationTokenSource();
                var prevCts = Interlocked.Exchange(ref _revertCts, localCts);
                if (prevCts != null && !ReferenceEquals(prevCts, localCts))
                    SVNShared.CancelAndDisposeLater(prevCts);
                CancellationToken token = localCts.Token;

                var opStart = DateTime.UtcNow;
                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;
                token.ThrowIfCancellationRequested();

                string singleRel;
                bool isRoot = string.Equals(elementFullPath, ".svn-root", StringComparison.Ordinal);
                if (isRoot)
                {
                    singleRel = ".";
                }
                else
                {
                    if (!TryGetRelativePath(root, elementFullPath, out string safePath))
                    {
                        LogToConsole("<color=#FF4444>Invalid path or path outside working copy.</color>");
                        return;
                    }
                    singleRel = NormalizeRelative(safePath);
                    if (string.IsNullOrWhiteSpace(singleRel))
                    {
                        LogToConsole("<color=#FF4444>Invalid path.</color>");
                        return;
                    }
                }

                var fresh = await GetFreshStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                List<string> targets;
                if (isRoot)
                {
                    targets = fresh.ContainsKey(".") && IsRevertable(fresh["."].Status)
                        ? new List<string> { "." }
                        : new List<string>();
                }
                else
                {
                    targets = fresh
                        .Where(x => IsRevertable(x.Value.Status))
                        .Select(x => NormalizeRelative(x.Key))
                        .Where(p => !string.IsNullOrWhiteSpace(p)
                            && (string.Equals(p, singleRel, StringComparison.OrdinalIgnoreCase)
                                || p.StartsWith(singleRel + "/", StringComparison.OrdinalIgnoreCase)))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(p => p.Count(c => c == '/'))
                        .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                if (targets.Count == 0)
                {
                    LogToConsole($"<color=#FFAA00>Nothing to revert for '{EscapeForTMP(elementName)}' (already reverted or stale). Status was '{EscapeForTMP(elementStatus)}'. If status is '?', use Add/Delete, not Revert.</color>");
                    return;
                }

                LogToConsole($"<b>[Revert]</b> Reverting: {EscapeForTMP(elementName)} ({targets.Count} item(s))...");
                await RevertTargetsAsync(root, targets, token).ConfigureAwait(false);
                await RefreshAfterRevertAsync().ConfigureAwait(false);

                var durationMs = (long)(DateTime.UtcNow - opStart).TotalMilliseconds;
                LogToConsole($"<color=green><b>[Revert]</b> Reverted: {EscapeForTMP(elementName)} durationMs={durationMs}</color>");
            }
            catch (OperationCanceledException)
            {
                LogToConsole("<color=#8B0000><b>[Revert]</b> Cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToConsole($"<color=#FFAA00><b>[Revert]</b> Failed:</color> {EscapeForTMP(ex.Message)}");
                await RefreshAfterRevertAsync().ConfigureAwait(false);
            }
            finally
            {
                ClearOperationToken(localCts);
                if (ownsProcessing) IsProcessing = false;
                if (hasLock)
                {
                    try { _operationLock.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }
                if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) == 1)
                {
                    try { _operationLock.Dispose(); } catch { }
                }
            }
        }

        public void CancelRevert()
        {
            try
            {
                var cts = Volatile.Read(ref _revertCts);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
                LogToConsole("<color=#8B0000><b>[Revert]</b> Cancel requested...</color>");
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                LogToConsole($"<color=#FFAA00>[Revert] Error during cancel:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            CancelRevert();

            var cts = Interlocked.Exchange(ref _revertCts, null);
            if (cts != null)
                SVNShared.CancelAndDisposeLater(cts);

            if (Volatile.Read(ref _activeOperations) == 0)
            {
                try { _operationLock.Dispose(); } catch { }
            }

            GC.SuppressFinalize(this);
        }
    }
}
