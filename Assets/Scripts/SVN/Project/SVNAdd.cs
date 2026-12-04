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
            if (Volatile.Read(ref _disposed) == 1) return;
            try { await AddAllAsync().ConfigureAwait(false); }
            catch (Exception ex) { SVNLogBridge.LogError($"[Add] AddAll failed: {ex.Message}"); }
        }

        public void AddSingleItem(SvnTreeElement element)
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            if (element == null) return;
            string fullPathSnapshot = element.FullPath;
            string nameSnapshot = element.Name;
            _ = AddSingleItemAsync(fullPathSnapshot, nameSnapshot);
        }

        public async void AddSelected()
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            var statusModule = svnManager.GetModule<SVNStatus>();
            List<(string FullPath, string Name)> selectionSnapshot = null;

            var data = statusModule?.GetCurrentData();
            if (data != null)
            {
                bool allIgnored = data.Count > 0 && data.All(e => e == null || e.Status == "I");
                if (allIgnored)
                {
                    SVNLogBridge.LogLine("<color=#FFAA00>[Add] You are in Ignored view. Switch to Modified view to add items.</color>");
                    return;
                }

                selectionSnapshot = data
                    .Where(e => e != null && e.IsChecked && e.Status == "?" && !string.IsNullOrWhiteSpace(e.FullPath))
                    .Select(e => (e.FullPath, e.Name ?? e.FullPath))
                    .ToList();
            }

            try { await AddSelectedAsync(selectionSnapshot).ConfigureAwait(false); }
            catch (Exception ex) { SVNLogBridge.LogError($"[Add] AddSelected failed: {ex.Message}"); }
        }

        public void Cancel()
        {
            try
            {
                var cts = Volatile.Read(ref _activeCTS);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
                SVNLogBridge.LogLine("<color=#8B0000>><b>[Add]</b> Cancellation requested...</color>");
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Add] Error during cancel: {ex.Message}"); }
        }

        private async Task AddAllAsync()
        {
            bool hasLock = false;
            bool ownsProcessing = false;
            CancellationTokenSource localCts = null;

            try
            {
                hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                if (!hasLock || IsProcessing) return;

                string root = NormalizeRoot(svnManager.WorkingDir);
                if (string.IsNullOrWhiteSpace(root)) return;

                ownsProcessing = true;
                IsProcessing = true;

                localCts = new CancellationTokenSource();
                Volatile.Write(ref _activeCTS, localCts);
                CancellationToken token = localCts.Token;

                ShowProgressBar();
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                SVNLogBridge.LogLine("<b>[Add]</b> Checking working copy locks...");
                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;

                SVNLogBridge.LogLine("<b>[Add]</b> Scanning for unversioned items...");
                var expanded = await GetFreshExpandedStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var candidates = expanded
                    .Where(x => x.Value.Status == "?")
                    .Select(x => NormalizeRelativePath(x.Key))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (candidates.Count == 0)
                {
                    SVNLogBridge.LogLine("<color=yellow>Nothing to add. All items are already tracked or ignored.</color>");
                    return;
                }

                var safeTargets = await ValidateUnversionedTargetsAsync(root, candidates, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (safeTargets.Count == 0)
                {
                    SVNLogBridge.LogLine("<color=yellow>Nothing to add after ignore validation.</color>");
                    return;
                }

                SVNLogBridge.LogLine($"Found <b>{safeTargets.Count}</b> unversioned target(s) after validation. Adding...");
                int filesAdded = await AddValidatedTargetsAsync(root, safeTargets, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                SVNLogBridge.LogLine($"<color=green><b>[SUCCESS]</b> {filesAdded} item(s) marked as 'Added'.</color>");
                SVNLogBridge.LogLine("<color=white>Note: You still need to <b>Commit</b> to upload them to the server.</color>");
                await RefreshStatusTreeAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SVNLogBridge.LogLine("<color=#8B0000>><b>[ABORTED]</b> Add operation cancelled by user.</color>");
            }
            catch (Exception ex)
            {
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
                hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                if (!hasLock || IsProcessing) return;

                string root = NormalizeRoot(svnManager.WorkingDir);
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
                    SVNLogBridge.LogLine($"<color=#FF4444>Cannot add '{name}'. Path is outside the working copy or invalid.</color>");
                    return;
                }

                string fullPhysicalPath = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPhysicalPath) && !Directory.Exists(fullPhysicalPath)) return;

                SVNLogBridge.LogLine($"<b>[Add]</b> Adding item: {name}...");

                var expanded = await GetFreshExpandedStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var candidates = expanded
                    .Where(x => x.Value.Status == "?")
                    .Select(x => NormalizeRelativePath(x.Key))
                    .Where(x => !string.IsNullOrWhiteSpace(x)
                        && (string.Equals(x, relativePath, StringComparison.OrdinalIgnoreCase)
                            || x.StartsWith(relativePath + "/", StringComparison.OrdinalIgnoreCase)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (candidates.Count == 0)
                {
                    if (Directory.Exists(fullPhysicalPath) || File.Exists(fullPhysicalPath))
                        candidates.Add(relativePath);
                }
                else if (!candidates.Contains(relativePath, StringComparer.OrdinalIgnoreCase))
                {
                    if (File.Exists(fullPhysicalPath))
                        candidates.Add(relativePath);
                }

                if (candidates.Count == 0)
                {
                    SVNLogBridge.LogLine($"<color=yellow>Nothing to add for '{name}'. Already tracked or ignored.</color>");
                    return;
                }

                var safeTargets = await ValidateUnversionedTargetsAsync(root, candidates, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (safeTargets.Count == 0)
                {
                    SVNLogBridge.LogLine($"<color=yellow>'{name}' is ignored or already tracked.</color>");
                    return;
                }

                int added = await AddValidatedTargetsAsync(root, safeTargets, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                SVNLogBridge.LogLine($"<color=green>Successfully added: {name} ({added} item(s))</color>");
                await RefreshStatusTreeAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SVNLogBridge.LogLine("<color=#8B0000>><b>[ABORTED]</b> Add operation cancelled.</color>");
            }
            catch (Exception ex)
            {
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
                hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                if (!hasLock || IsProcessing) return;

                string root = NormalizeRoot(svnManager.WorkingDir);
                if (string.IsNullOrWhiteSpace(root)) return;

                if (selectionSnapshot == null || selectionSnapshot.Count == 0)
                {
                    SVNLogBridge.LogLine("<color=yellow>No unversioned items selected.</color>");
                    return;
                }

                ownsProcessing = true;
                IsProcessing = true;
                localCts = new CancellationTokenSource();
                Volatile.Write(ref _activeCTS, localCts);
                CancellationToken token = localCts.Token;

                ShowProgressBar();
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                bool cleanupOk = await CleanupWorkingCopyAsync(root, token).ConfigureAwait(false);
                if (!cleanupOk) return;

                var snapshotRels = selectionSnapshot
                    .Select(s => { TryGetRelativePath(root, s.FullPath, out string rel); return NormalizeRelativePath(rel); })
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // FIX: tylko liście są prawdziwym zaznaczeniem.
                // Rodzice są IsChecked tylko dlatego, że UI auto-zaznacza rodziców jak dziecko jest zaznaczone.
                // Jak wrzucimy rodzica do targets, to DeduplicateToTopmost zostawi tylko rodzica,
                // a svn add na folderze jest rekurencyjny i doda WSZYSTKO pod nim, nie tylko zaznaczone.
                var leafRels = snapshotRels
                    .Where(rel => !snapshotRels.Any(other =>
                        !string.Equals(other, rel, StringComparison.OrdinalIgnoreCase) &&
                        other.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase)))
                    .ToList();

                var expanded = await GetFreshExpandedStatusAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                // Kandydat = ? który jest dokładnie liściem, albo jest pod liściem-folderem.
                // Plik-liść łapie tylko siebie. Folder-liść łapie wszystko pod sobą - i to jest zamierzone,
                // bo jak klikniesz sam folder, to chcesz cały folder.
                // Rodzic, który nie jest liściem, NIE łapie nic - svn add --parents sam dopisze mu A na ścieżce.
                var candidates = expanded
                    .Where(x => x.Value.Status == "?")
                    .Select(x => NormalizeRelativePath(x.Key))
                    .Where(x => !string.IsNullOrWhiteSpace(x) && IsInLeafSelection(x, leafRels))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                // Liście, których nie ma w expanded (np. świeży plik, status jeszcze go nie widzi) - dopisujemy tylko liście, nie rodziców
                foreach (string rel in leafRels)
                {
                    if (!candidates.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    {
                        string full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(full) || Directory.Exists(full))
                            candidates.Add(rel);
                    }
                }

                if (candidates.Count == 0)
                {
                    SVNLogBridge.LogLine("<color=yellow>No unversioned items selected (selection is stale or already tracked).</color>");
                    return;
                }

                var safeTargets = await ValidateUnversionedTargetsAsync(root, candidates, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (safeTargets.Count == 0)
                {
                    SVNLogBridge.LogLine("<color=yellow>Selected items are ignored or already tracked.</color>");
                    return;
                }

                SVNLogBridge.LogLine($"<b>[Add Selected]</b> Adding {safeTargets.Count} item(s)...");

                int added = 0;
                try
                {
                    added = await AddValidatedTargetsAsync(root, safeTargets, token).ConfigureAwait(false);
                }
                catch (Exception addEx)
                {
                    SVNLogBridge.LogLine($"<color=#FFAA00>[Add] Partial: {addEx.Message}</color>");
                }

                token.ThrowIfCancellationRequested();
                SVNLogBridge.LogLine($"<color=green><b>[SUCCESS]</b> {added} item(s) scheduled for addition. You can now Commit Selected.</color>");
                await RefreshStatusTreeAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                SVNLogBridge.LogLine("<color=#8B0000>><b>[ABORTED]</b> Add Selected cancelled.</color>");
            }
            catch (Exception ex)
            {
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
            foreach (string leaf in leafRels)
            {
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
                SVNLogBridge.LogLine("<color=#FFAA00>[Add] Ignore module unavailable - skipping all (fail-closed).</color>");
                return new List<string>();
            }

            var localAllowed = new List<string>();
            var ignoredDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string c in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(c)) continue;
                bool ignored = false;
                try { ignored = ignoreModule.IsPathIgnoredLocally(c); } catch { ignored = false; }
                if (ignored)
                {
                    string full = Path.Combine(root, c.Replace('/', Path.DirectorySeparatorChar));
                    if (Directory.Exists(full)) ignoredDirs.Add(c);
                    continue;
                }
                localAllowed.Add(c);
            }
            if (ignoredDirs.Count > 0)
                localAllowed = localAllowed.Where(p => !ignoredDirs.Any(d => p.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase))).ToList();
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
                    var chunk = localAllowed.Skip(i).Take(statusChunk).ToList();

                    var args = new List<string> { "status", "--no-ignore", "--depth", "empty" };
                    args.AddRange(chunk);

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
                        if (line[0] == '?')
                        {
                            if (allowedSet.Contains(rel)) nativeAllowed.Add(rel);
                        }
                    }
                }

                var result = new List<string>();
                foreach (string c in localAllowed)
                {
                    if (nativeAllowed.Contains(c))
                    {
                        result.Add(c);
                        continue;
                    }

                    if (reported.Contains(c))
                        continue;

                    bool parentIsUnversioned = nativeAllowed.Any(native =>
                        c.StartsWith(native + "/", StringComparison.OrdinalIgnoreCase));

                    if (parentIsUnversioned)
                        result.Add(c);
                }

                return result
                    .OrderBy(p => p.Count(c => c == '/'))
                    .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Add] Validate unversioned failed: {ex.Message} - skipping all (fail-closed).");
                return new List<string>();
            }
        }

        private async Task<int> AddValidatedTargetsAsync(string root, List<string> safeTargets, CancellationToken token)
        {
            if (safeTargets == null || safeTargets.Count == 0) return 0;

            // Deduplikacja jest teraz bezpieczna, bo safeTargets to już tylko liście.
            // Jak liściem jest folder, to pliki pod nim wypadną i svn add doda je rekurencyjnie - dobrze.
            // Jak liściem jest plik, to nie ma już rodzica w liście, więc nie zwinie się do rodzica.
            var deduped = DeduplicateToTopmost(safeTargets);

            const int chunkSize = 500;
            int total = deduped.Count;
            int chunkCount = (int)Math.Ceiling(total / (double)chunkSize);
            int filesAdded = 0;
            DateTime start = DateTime.UtcNow, lastUi = DateTime.MinValue;

            for (int c = 0; c < chunkCount; c++)
            {
                token.ThrowIfCancellationRequested();
                var chunk = deduped.Skip(c * chunkSize).Take(chunkSize).ToList();
                string tempFile = Path.Combine(Path.GetTempPath(), $"svn_add_{Guid.NewGuid():N}.txt");
                try
                {
                    await Task.Run(() => File.WriteAllLines(tempFile, chunk, new UTF8Encoding(false)), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    try
                    {
                        await SvnRunner.RunLiveAsync(
                            new[] { "add", "--parents", "--targets", tempFile },
                            root, line =>
                            {
                                if (string.IsNullOrWhiteSpace(line)) return;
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
                                    try { SVNLogBridge.LogLine($"<color=yellow>[Adding]</color> chunk {c + 1}/{chunkCount} | {current} item(s) | Speed: <b>{current / elapsed:F0} items/s</b>"); } catch { }
                                });
                            }, token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        string msg = ex.Message ?? "";
                        if (msg.Contains("already under version control") || msg.Contains("W150002") || msg.Contains("E200009") || msg.Contains("already versioned"))
                        {
                            SVNLogBridge.LogLine($"<color=#FFAA00>[Add] Some targets were already versioned, skipped.</color>");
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
                    try { if (svnUI?.OperationProgressBar != null) svnUI.OperationProgressBar.value = progress; } catch { }
                });
            }
            return filesAdded;
        }

        private static List<string> DeduplicateToTopmost(List<string> targets)
        {
            var sorted = targets
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(t => t.Count(c => c == '/'))
                .ThenBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var result = new List<string>();
            foreach (string t in sorted)
            {
                bool isDescendant = result.Any(parent =>
                    t.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase));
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
                SVNLogBridge.LogLine("<color=#FF4444><b>Cleanup timed out.</b></color>");
                return false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Add] Cleanup failed: {ex.Message}");
                return false;
            }
        }

        private async Task RefreshStatusTreeAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var statusModule = svnManager.GetModule<SVNStatus>();
            if (statusModule == null) return;
            try { await statusModule.RefreshModifiedInternal().ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { SVNLogBridge.LogError($"[Add] Failed to refresh status tree: {ex.Message}"); }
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
            if (value.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(p => p == "..")) return null;
            return string.Join("/", value.Split('/', StringSplitOptions.RemoveEmptyEntries));
        }

        private void FinalizeOperation(bool hasLock, CancellationTokenSource localCts, bool ownsProcessing)
        {
            if (localCts != null)
            {
                Interlocked.CompareExchange(ref _activeCTS, null, localCts);
                _ = Task.Delay(1000).ContinueWith(_ => { try { localCts.Dispose(); } catch { } });
            }
            if (hasLock)
            {
                if (ownsProcessing) IsProcessing = false;
                try { _operationLock.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }
            HideProgressBarAfterDelay(1.0f);
        }

        private void ShowProgressBar() => PostToMainThread(() =>
        {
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
                PostToMainThread(() =>
                {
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
                _ = Task.Delay(1000).ContinueWith(_ => { try { localCts.Dispose(); } catch { } });
            }
            _ = Task.Delay(1500).ContinueWith(_ => { try { _operationLock.Dispose(); } catch { } });
            GC.SuppressFinalize(this);
        }
    }
}