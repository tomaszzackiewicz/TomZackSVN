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
    public class SVNAutoLock : SVNBase, IDisposable
    {
        private const int FlagCheckMs = 500;
        private const int FastTriggerCooldownMs = 5000;
        private const int FallbackIntervalMs = 15000;
        private const int SvnTimeoutMs = 60000;
        private const int BusyWaitMaxMs = 15000;
        private const int LogThrottleMs = 60000;

        private int _enabledFlag;
        private int _loopRunning;
        private CancellationTokenSource _loopCts;
        private readonly object _loopGate = new object();
        private int _disposed;
        private const int ProtectedCacheTtlMs = 45000;
        private readonly object _protectedCacheGate = new object();
        private HashSet<string> _cachedProtectedPaths;
        private string _cachedProtectedRoot;
        private DateTime _protectedCacheUtc = DateTime.MinValue;

        private DateTime _lastPollUtc = DateTime.MinValue;
        private DateTime _lastOtherLockLogUtc = DateTime.MinValue;
        private DateTime _lastErrorLogUtc = DateTime.MinValue;

        public SVNAutoLock(SVNUI svnUI, SVNManager svnManager) : base(svnUI, svnManager)
        {
            if (svnManager != null)
                svnManager.OnProjectChanged += OnProjectChangedHandler;
        }

        private void OnProjectChangedHandler(SVNProject project)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (project == null || string.IsNullOrEmpty(project.workingDir)) return;

            InvalidateProtectedCache();

            string dir = project.workingDir;
            EnqueueOnMainThread(() =>
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                string current = NormalizeRoot(svnManager?.WorkingDir);
                string target = NormalizeRoot(dir);
                if (!string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                    return;

                if (svnUI?.LockDisplayArea != null)
                    SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, "", append: false);

                bool persisted = LoadPersisted(dir);
                SetEnabledInternal(persisted, persist: false);

                if (persisted)
                    LogToLockPanel("<color=#00E5FF>[AutoLock]</color> Enabled (remembered for this project).");
                else
                    LogToLockPanel("<color=#00E5FF>[AutoLock]</color> OFF for this project.");
            });
        }

        public bool Enabled
        {
            get => Interlocked.CompareExchange(ref _enabledFlag, 0, 0) == 1;
            set => SetEnabledInternal(value, persist: true);
        }

        private void SetEnabledInternal(bool value, bool persist)
        {
            if (Volatile.Read(ref _disposed) == 1 && value) return;

            Interlocked.Exchange(ref _enabledFlag, value ? 1 : 0);
            if (value)
                StartLoop();
            else
                StopLoop();

            if (persist)
                Persist(value);
        }

        // ================== PERSYSTENCJA ==================

        private static string PrefsKey(string workingDir) =>
            "SVN_AutoLock_" + NormalizeRoot(workingDir).ToUpperInvariant();

        private static bool LoadPersisted(string workingDir)
        {
            try
            {
                if (string.IsNullOrEmpty(workingDir)) return false;
                return PlayerPrefs.GetInt(PrefsKey(workingDir), 0) == 1;
            }
            catch { return false; }
        }

        private void Persist(bool value)
        {
            try
            {
                string dir = svnManager?.WorkingDir;
                if (string.IsNullOrEmpty(dir)) return;

                if (UnityMainThreadDispatcher.IsMainThread)
                {
                    PlayerPrefs.SetInt(PrefsKey(dir), value ? 1 : 0);
                }
                else
                {
                    string snapshot = dir;
                    EnqueueOnMainThread(() =>
                    {
                        PlayerPrefs.SetInt(PrefsKey(snapshot), value ? 1 : 0);
                    });
                }
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError("[AutoLock] Persist failed: " + ex.Message);
            }
        }

        // ================== PĘTLA ==================

        private void StartLoop()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            CancellationToken token;
            lock (_loopGate)
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
                if (Interlocked.Exchange(ref _loopRunning, 1) == 1) return;

                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _loopCts, null));
                var newCts = new CancellationTokenSource();
                _loopCts = newCts;
                token = newCts.Token;
            }

            _ = Task.Run(() => LoopAsync(token));
        }

        private void StopLoop()
        {
            lock (_loopGate)
            {
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _loopCts, null));
            }
        }

        private async Task LoopAsync(CancellationToken token)
        {
            DateTime lastFallbackUtc = DateTime.UtcNow;

            try
            {
                while (Enabled &&
                       !token.IsCancellationRequested &&
                       Volatile.Read(ref _disposed) == 0 &&
                       !SVNLogBridge.IsShuttingDown)
                {
                    var manager = svnManager;
                    if (manager != null)
                    {
                        bool diskActivity = manager.DiskChangesDetected;
                        bool fallbackDue = (DateTime.UtcNow - lastFallbackUtc).TotalMilliseconds >= FallbackIntervalMs;

                        if ((diskActivity || fallbackDue) && CooldownPassed())
                        {
                            bool ran = await TryPollAsync(manager, token).ConfigureAwait(false);
                            if (ran)
                                lastFallbackUtc = DateTime.UtcNow;
                        }
                    }

                    try { await Task.Delay(FlagCheckMs, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                bool shouldRestart = false;
                lock (_loopGate)
                {
                    Interlocked.Exchange(ref _loopRunning, 0);
                    shouldRestart = Enabled &&
                                    Volatile.Read(ref _disposed) == 0 &&
                                    !SVNLogBridge.IsShuttingDown;
                }

                if (shouldRestart)
                    StartLoop();
            }
        }

        private bool CooldownPassed() =>
            (DateTime.UtcNow - _lastPollUtc).TotalMilliseconds >= FastTriggerCooldownMs;

        private async Task<bool> TryPollAsync(SVNManager manager, CancellationToken token)
        {
            int waited = 0;
            while ((manager.IsProcessing || manager.IsUpdateRunning) && waited < BusyWaitMaxMs)
            {
                try { await Task.Delay(500, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
                waited += 500;
            }

            if (manager.IsProcessing || manager.IsUpdateRunning)
                return false;

            _lastPollUtc = DateTime.UtcNow;

            try
            {
                await PollOnceAsync(manager, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return false; }
            catch (TimeoutException)
            {
                LogThrottled(ref _lastErrorLogUtc,
                    "<color=#8B0000>>[AutoLock] SVN did not respond in time — will retry automatically. " +
                    "(Use 'Lock All Modified' if needed.)</color>");
            }
            catch (Exception ex)
            {
                LogThrottled(ref _lastErrorLogUtc, $"<color=#8B0000>>[AutoLock] {EscapeForTMP(ex.Message)}</color>");
            }

            return true;
        }

        // ================== POLL ==================

        // Block 8: SVNAutoLock.cs -> PollOnceAsync
        private async Task PollOnceAsync(SVNManager manager, CancellationToken token)
        {
            string expectedRoot = SvnRunner.ForceCleanPath(manager.WorkingDir);
            if (string.IsNullOrEmpty(expectedRoot)) return;

            try
            {
                if (!Directory.Exists(expectedRoot)) return;
            }
            catch
            {
                return;
            }

            string statusOutput = await RunWithTimeoutAsync(
                ct => SvnRunner.RunAsync("status --no-ignore", expectedRoot, token: ct),
                token).ConfigureAwait(false);

            if (string.IsNullOrEmpty(statusOutput)) return;
            if (!IsSameProjectRoot(manager, expectedRoot)) return;

            var modified = ParseModifiedFiles(statusOutput);
            if (modified.Count == 0) return;

            HashSet<string> protectedSet = null;
            try
            {
                protectedSet = await GetProtectedPathsCachedAsync(expectedRoot, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                // Jeśli nie uda się pobrać listy needs-lock, nie blokujemy polling-u.
            }

            if (!IsSameProjectRoot(manager, expectedRoot)) return;

            var lockModule = manager.GetModule<SVNLock>();
            var lockCache = manager.LockCache;
            if (lockModule != null && lockCache != null && !lockCache.IsValid())
            {
                try
                {
                    var refreshResult = await lockModule.RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    if (!refreshResult.Succeeded)
                    {
                        LogThrottled(ref _lastErrorLogUtc,
                            "<color=#8B0000>>[AutoLock] Lock cache unavailable — skipping this poll (will retry).</color>");
                        return;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    LogThrottled(ref _lastErrorLogUtc,
                        $"<color=#8B0000>>[AutoLock] Lock cache refresh failed — skipping poll: {EscapeForTMP(ex.Message)}</color>");
                    return;
                }
            }

            if (!IsSameProjectRoot(manager, expectedRoot)) return;

            string me = (manager.CurrentUserName ?? "").Trim();
            var toLock = new List<string>();
            int foreign = 0;

            IDictionary<string, SVNLockDetails> locksDict = lockCache?.Locks;

            foreach (var p in modified)
            {
                string normPath = NormalizePath(p, expectedRoot);
                if (protectedSet != null && protectedSet.Count > 0 && !protectedSet.Contains(normPath))
                    continue;

                if (locksDict != null && locksDict.TryGetValue(normPath, out var info))
                {
                    string owner = (info?.Owner ?? "").Trim();
                    if (!string.IsNullOrEmpty(owner) && owner.Equals(me, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!string.IsNullOrEmpty(owner))
                    {
                        foreign++;
                        continue;
                    }
                }
                toLock.Add(p);
            }

            if (toLock.Count == 0)
            {
                if (foreign > 0)
                    LogThrottled(ref _lastOtherLockLogUtc,
                        $"<color=#8B0000>>[AutoLock] {foreign} modified file(s) locked by someone else. " +
                        "Use Steal in the Locks panel if you really need them.</color>");
                return;
            }

            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_lock_{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllLinesAsync(targetsFile, toLock, new UTF8Encoding(false), token).ConfigureAwait(false);
                if (!IsSameProjectRoot(manager, expectedRoot)) return;

                await RunWithTimeoutAsync(
                    ct => SvnRunner.RunAsync($"lock --targets \"{targetsFile}\"", expectedRoot, token: ct),
                    token).ConfigureAwait(false);

                string names = string.Join(", ", toLock.Select(p => EscapeForTMP(Path.GetFileName(p))));
                LogToLockPanel($"<color=green>[AutoLock] Locked {toLock.Count} file(s): {names}</color>");

                SVNStatus.ClearLockCache();
                var freshLockModule = manager.GetModule<SVNLock>();
                if (freshLockModule != null)
                {
                    try { await freshLockModule.RefreshLockCacheAsync(true, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                EnqueueOnMainThread(() => manager.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
            }
            finally
            {
                try { if (File.Exists(targetsFile)) File.Delete(targetsFile); } catch { }
            }
        }

        // ================== POMOCNICZE ==================

        private static List<string> ParseModifiedFiles(string statusOutput)
        {
            var modified = new List<string>();
            if (string.IsNullOrEmpty(statusOutput)) return modified;

            foreach (var raw in statusOutput.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length < 9) continue;

                char contentStatus = line[0];
                if (contentStatus != 'M') continue;

                string p = line.Substring(8).Trim();
                if (string.IsNullOrWhiteSpace(p)) continue;

                p = new string(p.Where(c => !char.IsControl(c) && c != '\u00A0').ToArray()).Trim();
                if (string.IsNullOrWhiteSpace(p)) continue;

                modified.Add(p.Replace('\\', '/'));
            }

            return modified;
        }

        private static async Task<T> RunWithTimeoutAsync<T>(
            Func<CancellationToken, Task<T>> op,
            CancellationToken outerToken)
        {
            using var timeoutCts = new CancellationTokenSource(SvnTimeoutMs);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken, timeoutCts.Token);

            try
            {
                return await op(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !outerToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }

        private void LogThrottled(ref DateTime lastUtc, string message)
        {
            if ((DateTime.UtcNow - lastUtc).TotalMilliseconds < LogThrottleMs) return;
            lastUtc = DateTime.UtcNow;
            LogToLockPanel(message);
        }

        private static string NormalizeRoot(string path) =>
            (path ?? "").Replace('\\', '/').Trim().TrimEnd('/');

        private static string NormalizePath(string path, string workingDir)
        {
            if (string.IsNullOrEmpty(path)) return "";

            string root = NormalizeRoot(workingDir);
            path = path.Replace('\\', '/');

            if (!string.IsNullOrEmpty(root) &&
                path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(root.Length + 1);
            }
            return path.TrimStart('/');
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private void EnqueueOnMainThread(Action action)
        {
            if (action == null || Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (UnityMainThreadDispatcher.IsMainThread)
            {
                action();
                return;
            }
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                    action();
            });
        }

        private void LogToLockPanel(string message, bool append = true)
        {
            EnqueueOnMainThread(() =>
            {
                if (svnUI?.LockDisplayArea != null)
                    SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, message, append: append);
                else
                    SVNLogBridge.LogLine(message, append);
            });
        }

        // ================== DISPOSE ==================

        // Block 11: SVNAutoLock.cs -> Dispose
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            Interlocked.Exchange(ref _enabledFlag, 0);
            StopLoop();
            InvalidateProtectedCache();

            if (svnManager != null)
                svnManager.OnProjectChanged -= OnProjectChangedHandler;

            GC.SuppressFinalize(this);
        }

        private void InvalidateProtectedCache()
        {
            lock (_protectedCacheGate)
            {
                _cachedProtectedPaths = null;
                _cachedProtectedRoot = null;
                _protectedCacheUtc = DateTime.MinValue;
            }
        }

        private bool IsSameProjectRoot(SVNManager manager, string expectedRoot)
        {
            string currentRoot = SvnRunner.ForceCleanPath(manager?.WorkingDir);
            if (!string.Equals(expectedRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
            {
                LogThrottled(ref _lastErrorLogUtc,
                    "<color=#8B0000>>[AutoLock] Project changed mid-poll — aborting this iteration.</color>");
                return false;
            }
            return true;
        }

        // Block 10: SVNAutoLock.cs -> GetProtectedPathsCachedAsync
        private async Task<HashSet<string>> GetProtectedPathsCachedAsync(string root, CancellationToken token)
        {
            string normRoot = NormalizeRoot(root);
            if (string.IsNullOrEmpty(normRoot))
                return null;

            DateTime now = DateTime.UtcNow;
            lock (_protectedCacheGate)
            {
                if (_cachedProtectedPaths != null &&
                    string.Equals(_cachedProtectedRoot, normRoot, StringComparison.OrdinalIgnoreCase) &&
                    (now - _protectedCacheUtc).TotalMilliseconds < ProtectedCacheTtlMs)
                {
                    return new HashSet<string>(_cachedProtectedPaths, StringComparer.OrdinalIgnoreCase);
                }
            }

            var protectedRaw = await RunWithTimeoutAsync(
                ct => SvnRunner.GetProtectedPathsAsync(root, ct),
                token).ConfigureAwait(false);

            if (protectedRaw == null)
                return null;

            var set = new HashSet<string>(
                protectedRaw
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => NormalizePath(p, root)),
                StringComparer.OrdinalIgnoreCase);

            lock (_protectedCacheGate)
            {
                _cachedProtectedPaths = set;
                _cachedProtectedRoot = normRoot;
                _protectedCacheUtc = DateTime.UtcNow;
            }

            return new HashSet<string>(set, StringComparer.OrdinalIgnoreCase);
        }
    }
}
