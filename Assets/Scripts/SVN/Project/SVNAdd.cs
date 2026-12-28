using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNAdd : SVNBase, IDisposable
    {
        private CancellationTokenSource _activeCTS;
        private readonly SemaphoreSlim _operationLock = new SemaphoreSlim(1, 1);
        private const int CleanupTimeoutSeconds = 30;
        private int _disposed;

        public SVNAdd(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            UnityMainThreadDispatcher.EnsureExists();
        }

        public async void AddAll()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            try
            {
                await AddAllAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] AddAll failed: {ex.Message}");
            }
        }

        public void AddSingleItem(SvnTreeElement element)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (element == null) return;

            string fullPathSnapshot = element.FullPath;
            string nameSnapshot = element.Name;

            _ = AddSingleItemAsync(fullPathSnapshot, nameSnapshot).ContinueWith(t =>
            {
                if (t.IsFaulted && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] AddSingleItem failed: {t.Exception?.InnerException?.Message}");
            }, TaskScheduler.Default);
        }

        public async void AddSelected()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            var statusModule = svnManager?.GetModule<SVNStatus>();
            List<(string FullPath, string Name)> selectionSnapshot = null;

            var data = statusModule?.GetCurrentData();
            if (data != null)
            {
                bool allIgnored = data.Count > 0;
                for (int i = 0; i < data.Count; i++)
                {
                    var item = data[i];
                    if (item != null && item.Status != "I")
                    {
                        allIgnored = false;
                        break;
                    }
                }

                if (allIgnored)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine("<color=#FFAA00>[Add] You are in Ignored view. Switch to Modified view to add items.</color>");
                    return;
                }

                selectionSnapshot = new List<(string FullPath, string Name)>();
                for (int i = 0; i < data.Count; i++)
                {
                    var e = data[i];
                    if (e != null && e.IsChecked && e.Status == "?" && !string.IsNullOrWhiteSpace(e.FullPath))
                        selectionSnapshot.Add((e.FullPath, e.Name ?? e.FullPath));
                }
            }

            try
            {
                await AddSelectedAsync(selectionSnapshot).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] AddSelected failed: {ex.Message}");
            }
        }

        public void Cancel()
        {
            try
            {
                var cts = Volatile.Read(ref _activeCTS);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<color=#8B0000>><b>[Add]</b> Cancellation requested...</color>");
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] Error during cancel: {ex.Message}");
            }
        }

        private async Task AddAllAsync()
        {
            bool hasLock = false;
            bool ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                if (!hasLock) return;

                if (Volatile.Read(ref _disposed) == 1 || IsProcessing || (svnManager != null && svnManager.IsUpdateRunning))
                    return;

                string root = NormalizeRoot(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root)) return;

                ownsProcessing = true;
                IsProcessing = true;

                localCts = new CancellationTokenSource();
                Volatile.Write(ref _activeCTS, localCts);
                CancellationToken token = localCts.Token;

                ShowProgressBar();
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<b>[Add]</b> Checking working copy locks...");

                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;

                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<b>[Add]</b> Scanning for unversioned items...");

                var expanded = await GetFreshExpandedStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var candidatesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in expanded)
                {
                    if (kvp.Value.Status == "?")
                    {
                        string rel = NormalizeRelativePath(kvp.Key);
                        if (!string.IsNullOrWhiteSpace(rel))
                            candidatesSet.Add(rel);
                    }
                }

                if (candidatesSet.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine("<color=yellow>Nothing to add. All items are already tracked or ignored.</color>");
                    return;
                }

                var candidates = new List<string>(candidatesSet);
                var safeTargets = await ValidateUnversionedTargetsAsync(root, candidates, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (safeTargets.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine("<color=yellow>Nothing to add after ignore validation.</color>");
                    return;
                }

                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine($"Found <b>{safeTargets.Count}</b> unversioned target(s) after validation. Adding...");

                int filesAdded = await AddValidatedTargetsAsync(root, safeTargets, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogLine($"<color=green><b>[SUCCESS]</b> {filesAdded} item(s) marked as 'Added'.</color>");
                    SVNLogBridge.LogLine("<color=white>Note: You still need to <b>Commit</b> to upload them to the server.</color>");
                }

                await RefreshStatusTreeAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<color=#8B0000>><b>[ABORTED]</b> Add operation cancelled by user.</color>");
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] Error during AddAll: {ex.Message}");
            }
            finally
            {
                FinalizeOperation(hasLock, localCts, ownsProcessing);
            }
        }

        private async Task AddSingleItemAsync(string fullPath, string name)
        {
            bool hasLock = false, ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                if (!hasLock) return;

                if (Volatile.Read(ref _disposed) == 1 || IsProcessing || (svnManager != null && svnManager.IsUpdateRunning))
                    return;

                string root = NormalizeRoot(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root)) return;

                ownsProcessing = true;
                IsProcessing = true;
                localCts = new CancellationTokenSource();
                Volatile.Write(ref _activeCTS, localCts);
                CancellationToken token = localCts.Token;

                ShowProgressBar();

                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;

                if (!TryGetRelativePath(root, fullPath, out string relativePath))
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine($"<color=#FF4444>Cannot add '{name}'. Path is outside the working copy or invalid.</color>");
                    return;
                }

                string fullPhysicalPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPhysicalPath) && !Directory.Exists(fullPhysicalPath)) return;

                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine($"<b>[Add]</b> Adding item: {name}...");

                var expanded = await GetFreshExpandedStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                string prefix = relativePath + "/";
                var candidatesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var kvp in expanded)
                {
                    if (kvp.Value.Status != "?") continue;
                    string rel = NormalizeRelativePath(kvp.Key);
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    if (string.Equals(rel, relativePath, StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        candidatesSet.Add(rel);
                    }
                }

                if (candidatesSet.Count == 0)
                {
                    if (Directory.Exists(fullPhysicalPath) || File.Exists(fullPhysicalPath))
                        candidatesSet.Add(relativePath);
                }
                else if (!candidatesSet.Contains(relativePath) && File.Exists(fullPhysicalPath))
                {
                    candidatesSet.Add(relativePath);
                }

                if (candidatesSet.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine($"<color=yellow>Nothing to add for '{name}'. Already tracked or ignored.</color>");
                    return;
                }

                var candidates = new List<string>(candidatesSet);
                var safeTargets = await ValidateUnversionedTargetsAsync(root, candidates, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (safeTargets.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine($"<color=yellow>'{name}' is ignored or already tracked.</color>");
                    return;
                }

                int added = await AddValidatedTargetsAsync(root, safeTargets, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine($"<color=green>Successfully added: {name} ({added} item(s))</color>");

                await RefreshStatusTreeAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<color=#8B0000>><b>[ABORTED]</b> Add operation cancelled.</color>");
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"<color=#FFAA00>Add Error: {ex.Message}</color>");
            }
            finally
            {
                FinalizeOperation(hasLock, localCts, ownsProcessing);
            }
        }

        private async Task AddSelectedAsync(List<(string FullPath, string Name)> selectionSnapshot)
        {
            bool hasLock = false, ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                if (!hasLock) return;

                if (Volatile.Read(ref _disposed) == 1 || IsProcessing || (svnManager != null && svnManager.IsUpdateRunning))
                    return;

                string root = NormalizeRoot(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root)) return;

                if (selectionSnapshot == null || selectionSnapshot.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine("<color=yellow>No unversioned items selected.</color>");
                    return;
                }

                ownsProcessing = true;
                IsProcessing = true;
                localCts = new CancellationTokenSource();
                Volatile.Write(ref _activeCTS, localCts);
                CancellationToken token = localCts.Token;

                ShowProgressBar();
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;

                var snapshotRelsSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < selectionSnapshot.Count; i++)
                {
                    var item = selectionSnapshot[i];
                    if (TryGetRelativePath(root, item.FullPath, out string rel))
                    {
                        string norm = NormalizeRelativePath(rel);
                        if (!string.IsNullOrWhiteSpace(norm))
                            snapshotRelsSet.Add(norm);
                    }
                }

                var snapshotRels = new List<string>(snapshotRelsSet);
                var leafRels = new List<string>();
                for (int i = 0; i < snapshotRels.Count; i++)
                {
                    string rel = snapshotRels[i];
                    string prefix = rel + "/";
                    bool hasSelectedDescendant = false;

                    for (int j = 0; j < snapshotRels.Count; j++)
                    {
                        if (i == j) continue;
                        string other = snapshotRels[j];
                        if (other.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            hasSelectedDescendant = true;
                            break;
                        }
                    }

                    if (!hasSelectedDescendant)
                        leafRels.Add(rel);
                }

                var expanded = await GetFreshExpandedStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var candidatesSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in expanded)
                {
                    if (kvp.Value.Status != "?") continue;
                    string rel = NormalizeRelativePath(kvp.Key);
                    if (!string.IsNullOrWhiteSpace(rel) && IsInLeafSelection(rel, leafRels))
                        candidatesSet.Add(rel);
                }

                for (int i = 0; i < leafRels.Count; i++)
                {
                    string rel = leafRels[i];
                    if (!candidatesSet.Contains(rel))
                    {
                        string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(full) || Directory.Exists(full))
                            candidatesSet.Add(rel);
                    }
                }

                if (candidatesSet.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine("<color=yellow>No unversioned items selected (selection is stale or already tracked).</color>");
                    return;
                }

                var safeTargets = await ValidateUnversionedTargetsAsync(root, new List<string>(candidatesSet), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (safeTargets.Count == 0)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine("<color=yellow>Selected items are ignored or already tracked.</color>");
                    return;
                }

                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine($"<b>[Add Selected]</b> Adding {safeTargets.Count} item(s)...");

                int added = 0;
                try
                {
                    added = await AddValidatedTargetsAsync(root, safeTargets, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception addEx)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine($"<color=#FFAA00>[Add] Partial: {addEx.Message}</color>");
                }

                token.ThrowIfCancellationRequested();
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine($"<color=green><b>[SUCCESS]</b> {added} item(s) scheduled for addition. You can now Commit Selected.</color>");

                await RefreshStatusTreeAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<color=#8B0000>><b>[ABORTED]</b> Add Selected cancelled.</color>");
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"<color=#FFAA00>Add Selected Error: {ex.Message}</color>");
                try { await RefreshStatusTreeAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            }
            finally
            {
                FinalizeOperation(hasLock, localCts, ownsProcessing);
            }
        }

        private static bool IsInLeafSelection(string candidate, List<string> leafRels)
        {
            for (int i = 0; i < leafRels.Count; i++)
            {
                string leaf = leafRels[i];
                if (string.Equals(candidate, leaf, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (candidate.StartsWith(leaf + "/", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private async Task<List<string>> ValidateUnversionedTargetsAsync(string root, List<string> candidates, CancellationToken token)
        {
            if (candidates == null || candidates.Count == 0) return new List<string>();

            var ignoreModule = svnManager?.GetModule<SVNIgnore>();
            if (ignoreModule == null)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<color=#FFAA00>[Add] Ignore module unavailable - skipping all (fail-closed).</color>");
                return new List<string>();
            }

            var localAllowed = new List<string>();
            var ignoredDirs = new List<string>();

            for (int i = 0; i < candidates.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                string c = candidates[i];
                if (string.IsNullOrWhiteSpace(c)) continue;

                bool ignored = false;
                try { ignored = ignoreModule.IsPathIgnoredLocally(c); }
                catch { ignored = false; }

                if (ignored)
                {
                    string full = Path.Combine(root, c.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(full))
                        ignoredDirs.Add(c + "/");
                    continue;
                }
                localAllowed.Add(c);
            }

            if (ignoredDirs.Count > 0)
            {
                var filtered = new List<string>(localAllowed.Count);
                for (int i = 0; i < localAllowed.Count; i++)
                {
                    string p = localAllowed[i];
                    bool underIgnoredDir = false;
                    for (int j = 0; j < ignoredDirs.Count; j++)
                    {
                        if (p.StartsWith(ignoredDirs[j], StringComparison.OrdinalIgnoreCase))
                        {
                            underIgnoredDir = true;
                            break;
                        }
                    }
                    if (!underIgnoredDir) filtered.Add(p);
                }
                localAllowed = filtered;
            }

            if (localAllowed.Count == 0) return new List<string>();

            var allowedSet = new HashSet<string>(localAllowed, StringComparer.OrdinalIgnoreCase);
            var nativeAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                const int statusChunk = 50;
                for (int i = 0; i < localAllowed.Count; i += statusChunk)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(statusChunk, localAllowed.Count - i);

                    var args = new List<string>(4 + count) { "status", "--no-ignore", "--depth", "empty" };
                    for (int k = 0; k < count; k++)
                        args.Add(localAllowed[i + k]);

                    string output = await SvnRunner.RunAsync(args.ToArray(), root, false, token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(output)) continue;

                    using var reader = new StringReader(output);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length < 8) continue;
                        string p = line.Substring(8).Trim();
                        if (string.IsNullOrWhiteSpace(p)) continue;

                        string rel = Path.IsPathRooted(p)
                            ? (TryGetRelativePath(root, p, out string r2) ? NormalizeRelativePath(r2) : null)
                            : NormalizeRelativePath(p);
                        if (string.IsNullOrWhiteSpace(rel)) continue;

                        reported.Add(rel);
                        if (line[0] == '?' && allowedSet.Contains(rel))
                            nativeAllowed.Add(rel);
                    }
                }

                var nativeList = new List<string>(nativeAllowed);
                var result = new List<string>();

                for (int i = 0; i < localAllowed.Count; i++)
                {
                    string c = localAllowed[i];
                    if (nativeAllowed.Contains(c))
                    {
                        result.Add(c);
                        continue;
                    }

                    if (reported.Contains(c))
                        continue;

                    for (int j = 0; j < nativeList.Count; j++)
                    {
                        if (c.StartsWith(nativeList[j] + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            result.Add(c);
                            break;
                        }
                    }
                }

                result.Sort((a, b) =>
                {
                    int depthA = CountChar(a, '/');
                    int depthB = CountChar(b, '/');
                    int cmp = depthA.CompareTo(depthB);
                    return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a, b);
                });

                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] Validate unversioned failed: {ex.Message} - skipping all (fail-closed).");
                return new List<string>();
            }
        }

        private async Task<int> AddValidatedTargetsAsync(string root, List<string> safeTargets, CancellationToken token)
        {
            if (safeTargets == null || safeTargets.Count == 0) return 0;

            var deduped = DeduplicateToTopmost(safeTargets);

            const int chunkSize = 500;
            int total = deduped.Count;
            int chunkCount = (int)Math.Ceiling(total / (double)chunkSize);
            int filesAdded = 0;
            DateTime start = DateTime.UtcNow, lastUi = DateTime.MinValue;
            var utf8NoBom = new UTF8Encoding(false);

            for (int c = 0; c < chunkCount; c++)
            {
                token.ThrowIfCancellationRequested();

                int startIdx = c * chunkSize;
                int count = Math.Min(chunkSize, total - startIdx);
                var chunk = new List<string>(count);
                for (int i = 0; i < count; i++)
                    chunk.Add(deduped[startIdx + i]);

                string tempFile = Path.Combine(Path.GetTempPath(), $"svn_add_{Guid.NewGuid():N}.txt");
                try
                {
                    await Task.Run(() => File.WriteAllLines(tempFile, chunk, utf8NoBom), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    try
                    {
                        await SvnRunner.RunLiveAsync(
                            new[] { "add", "--parents", "--targets", tempFile },
                            root, line =>
                            {
                                if (SVNLogBridge.IsShuttingDown || string.IsNullOrWhiteSpace(line)) return;
                                if (line.Contains("already under version control") || line.Contains("W150002"))
                                    return;
                                string trimmed = line.TrimStart();
                                if (trimmed.Length < 2 || trimmed[0] != 'A' || trimmed[1] != ' ') return;

                                int current = Interlocked.Increment(ref filesAdded);
                                var now = DateTime.UtcNow;
                                if ((now - lastUi).TotalMilliseconds < 200) return;
                                lastUi = now;
                                double elapsed = Math.Max((now - start).TotalSeconds, 0.1);
                                PostToMainThread(() =>
                                {
                                    if (SVNLogBridge.IsShuttingDown) return;
                                    try { SVNLogBridge.LogLine($"<color=yellow>[Adding]</color> chunk {c + 1}/{chunkCount} | {current} item(s) | Speed: <b>{current / elapsed:F0} items/s</b>"); } catch { }
                                });
                            }, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        string msg = ex.Message ?? string.Empty;
                        if (msg.Contains("already under version control") || msg.Contains("W150002") || msg.Contains("E200009") || msg.Contains("already versioned"))
                        {
                            if (!SVNLogBridge.IsShuttingDown)
                                SVNLogBridge.LogLine("<color=#FFAA00>[Add] Some targets were already versioned, skipped.</color>");
                        }
                        else
                        {
                            throw;
                        }
                    }
                }
                finally { SafeDelete(tempFile); }

                float progress = Mathf.Clamp01(0.1f + 0.8f * ((c + 1) / (float)chunkCount));
                PostToMainThread(() =>
                {
                    if (SVNLogBridge.IsShuttingDown) return;
                    try { if (svnUI?.OperationProgressBar != null) svnUI.OperationProgressBar.value = progress; } catch { }
                });
            }
            return filesAdded;
        }

        private static List<string> DeduplicateToTopmost(List<string> targets)
        {
            var uniqueSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < targets.Count; i++)
            {
                string t = targets[i];
                if (!string.IsNullOrWhiteSpace(t))
                    uniqueSet.Add(t);
            }

            var sorted = new List<string>(uniqueSet);
            sorted.Sort((a, b) =>
            {
                int depthA = CountChar(a, '/');
                int depthB = CountChar(b, '/');
                int cmp = depthA.CompareTo(depthB);
                return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a, b);
            });

            var result = new List<string>(sorted.Count);
            for (int i = 0; i < sorted.Count; i++)
            {
                string t = sorted[i];
                bool isDescendant = false;

                for (int j = 0; j < result.Count; j++)
                {
                    if (t.StartsWith(result[j] + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        isDescendant = true;
                        break;
                    }
                }

                if (!isDescendant)
                    result.Add(t);
            }
            return result;
        }

        private async Task<Dictionary<string, SVNStatus.SvnChangeInfo>> GetFreshExpandedStatusAsync(string root, CancellationToken token)
        {
            var dict = await SVNStatus.GetChangesDictionaryAsync(root, expandUnversioned: true, cancellationToken: token).ConfigureAwait(false);
            return dict ?? new Dictionary<string, SVNStatus.SvnChangeInfo>(StringComparer.OrdinalIgnoreCase);
        }

        private async Task<bool> CleanupWorkingCopyAsync(string root, CancellationToken token)
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(CleanupTimeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);
            try
            {
                await SvnRunner.RunAsync("cleanup", root, false, linkedCts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !token.IsCancellationRequested)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine("<color=#FF4444><b>Cleanup timed out.</b></color>");
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] Cleanup failed: {ex.Message}");
                return false;
            }
        }

        private async Task RefreshStatusTreeAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (SVNLogBridge.IsShuttingDown || Volatile.Read(ref _disposed) == 1) return;

            var statusModule = svnManager?.GetModule<SVNStatus>();
            if (statusModule == null) return;
            try
            {
                await statusModule.RefreshModifiedInternal().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Add] Failed to refresh status tree: {ex.Message}");
            }
        }

        private string NormalizeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return string.Empty;
            try { return Path.GetFullPath(root.Trim()).Replace('\\', '/').TrimEnd('/'); }
            catch { return root.Replace('\\', '/').TrimEnd('/'); }
        }

        private bool TryGetRelativePath(string root, string path, out string relativePath)
        {
            relativePath = null;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return false;
            string normRoot = NormalizeRoot(root);
            string normInput = path.Replace('\\', '/').Trim();
            try
            {
                string candidate = Path.IsPathRooted(normInput)
                    ? Path.GetFullPath(normInput)
                    : Path.GetFullPath(Path.Combine(normRoot, normInput));
                candidate = candidate.Replace('\\', '/').TrimEnd('/');
                if (candidate.Equals(normRoot, StringComparison.OrdinalIgnoreCase)) { relativePath = ""; return true; }
                string rootWithSlash = normRoot + "/";
                if (!candidate.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase)) return false;
                relativePath = candidate.Substring(rootWithSlash.Length).Replace('\\', '/').Trim('/');
                return !string.IsNullOrWhiteSpace(relativePath);
            }
            catch { return false; }
        }

        private string NormalizeRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string value = path.Replace('\\', '/').Trim().Trim('/');
            if (string.IsNullOrWhiteSpace(value)) return null;

            string[] parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var cleanParts = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (p == "..") return null;
                if (p.Length > 0 && p != ".") cleanParts.Add(p);
            }

            return cleanParts.Count == 0 ? null : string.Join("/", cleanParts);
        }

        private static int CountChar(string value, char target)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            int count = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] == target) count++;
            }
            return count;
        }

        private void FinalizeOperation(bool hasLock, CancellationTokenSource localCts, bool ownsProcessing)
        {
            if (localCts != null)
            {
                Interlocked.CompareExchange(ref _activeCTS, null, localCts);
                _ = Task.Delay(1000).ContinueWith(_ =>
                {
                    try { localCts.Dispose(); } catch { }
                }, TaskScheduler.Default);
            }

            if (hasLock)
            {
                if (ownsProcessing) IsProcessing = false;
                try { _operationLock.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }

            if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                HideProgressBarAfterDelay(1.0f);
        }

        private void ShowProgressBar() => PostToMainThread(() =>
        {
            if (SVNLogBridge.IsShuttingDown || Volatile.Read(ref _disposed) == 1) return;
            try
            {
                if (svnUI?.OperationProgressBar == null) return;
                svnUI.OperationProgressBar.gameObject.SetActive(true);
                svnUI.OperationProgressBar.value = 0.1f;
            }
            catch { }
        });

        private void HideProgressBarAfterDelay(float seconds) => _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay((int)(seconds * 1000)).ConfigureAwait(false);
                if (SVNLogBridge.IsShuttingDown || Volatile.Read(ref _disposed) == 1) return;
                PostToMainThread(() =>
                {
                    if (SVNLogBridge.IsShuttingDown || Volatile.Read(ref _disposed) == 1) return;
                    try
                    {
                        if (svnUI?.OperationProgressBar == null || IsProcessing) return;
                        svnUI.OperationProgressBar.gameObject.SetActive(false);
                        svnUI.OperationProgressBar.value = 0f;
                    }
                    catch { }
                });
            }
            catch { }
        });

        private static void SafeDelete(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            Cancel();
            var localCts = Interlocked.Exchange(ref _activeCTS, null);
            if (localCts != null)
            {
                _ = Task.Delay(1000).ContinueWith(_ =>
                {
                    try { localCts.Dispose(); } catch { }
                }, TaskScheduler.Default);
            }
            _ = Task.Delay(1500).ContinueWith(_ =>
            {
                try { _operationLock.Dispose(); } catch { }
            }, TaskScheduler.Default);
            GC.SuppressFinalize(this);
        }
    }
}
