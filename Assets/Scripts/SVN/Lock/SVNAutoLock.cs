using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
        private string _enabledRoot;
        private int _manualToggleFlag;
        private int _protectedCacheGeneration;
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
            {
                svnManager.OnProjectChanged += OnProjectChangedHandler;
                svnManager.OnRepositoryStateChanged += InvalidateProtectedCache;
            }
            string currentRoot = svnManager?.WorkingDir;
            if (!string.IsNullOrWhiteSpace(currentRoot))
            {
                EnqueueOnMainThread(() =>
                {
                    if (Volatile.Read(ref _manualToggleFlag) == 1) return;
                    if (!string.Equals(NormalizeRoot(svnManager?.WorkingDir),
                            NormalizeRoot(currentRoot), StringComparison.OrdinalIgnoreCase))
                        return;
                    SetEnabledInternal(LoadPersisted(currentRoot), persist: false);
                });
            }
        }

        private void OnProjectChangedHandler(SVNProject project)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            InvalidateProtectedCache();

            if (project == null || string.IsNullOrEmpty(project.workingDir))
            {
                // FIX: brak projektu = AutoLock OFF. Wczesniej zostawal wlaczony
                // na stanie poprzedniego projektu.
                EnqueueOnMainThread(() =>
                {
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
                    SetEnabledInternal(false, persist: false);
                });
                return;
            }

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
            set
            {
                Interlocked.Exchange(ref _manualToggleFlag, 1);
                SetEnabledInternal(value, persist: true);
            }
        }

        private void SetEnabledInternal(bool value, bool persist)
        {
            if (Volatile.Read(ref _disposed) == 1 && value) return;

            // FIX: AutoLock dziala tylko dla roota, dla ktorego zostal wlaczony.
            // Przy zmianie projektu, zanim dojdzie OnProjectChanged, poll dla nowego roota jest blokowany.
            Volatile.Write(ref _enabledRoot, value ? NormalizeRoot(svnManager?.WorkingDir) : null);
            Interlocked.Exchange(ref _enabledFlag, value ? 1 : 0);
            if (value)
                StartLoop();
            else
                StopLoop();

            if (persist)
                Persist(value);
        }

        // ================== PERSYSTENCJA ==================

        private static string LegacyPrefsKey(string workingDir) =>
            "SVN_AutoLock_" + NormalizeRoot(workingDir).ToUpperInvariant();

        private static string PrefsKey(string workingDir)
        {
            string root = NormalizeRoot(workingDir).ToUpperInvariant();
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(root));
            var sb = new StringBuilder("SVN_AutoLock_", 13 + 32);
            for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }

        private static bool LoadPersisted(string workingDir)
        {
            try
            {
                if (string.IsNullOrEmpty(workingDir)) return false;
                string key = PrefsKey(workingDir);
                if (PlayerPrefs.HasKey(key))
                    return PlayerPrefs.GetInt(key, 0) == 1;
                return PlayerPrefs.GetInt(LegacyPrefsKey(workingDir), 0) == 1;
            }
            catch { return false; }
        }

        private static void SavePersisted(string workingDir, bool value)
        {
            PlayerPrefs.SetInt(PrefsKey(workingDir), value ? 1 : 0);
            PlayerPrefs.SetInt(LegacyPrefsKey(workingDir), value ? 1 : 0);
            PlayerPrefs.Save();
        }

        private void Persist(bool value)
        {
            try
            {
                string dir = svnManager?.WorkingDir;
                if (string.IsNullOrEmpty(dir)) return;

                if (UnityMainThreadDispatcher.IsMainThread)
                {
                    SavePersisted(dir, value);
                }
                else
                {
                    string snapshot = dir;
                    EnqueueOnMainThread(() => SavePersisted(snapshot, value));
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
            // FIX: pierwszy poll od razu po wlaczeniu, a nie dopiero po FallbackIntervalMs.
            DateTime lastFallbackUtc = DateTime.MinValue;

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
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                LogThrottled(ref _lastErrorLogUtc, "<color=#8B0000>[AutoLock] Loop error — retrying.</color>");
                SVNLogBridge.LogError("[AutoLock] Loop: " + ex.Message);
                try { await Task.Delay(5000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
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
                    "<color=#8B0000>[AutoLock] SVN did not respond in time — will retry automatically. " +
                    "(Use 'Lock All Modified' if needed.)</color>");
            }
            catch (Exception ex)
            {
                LogThrottled(ref _lastErrorLogUtc, "<color=#8B0000>[AutoLock] Poll failed — will retry automatically.</color>");
                SVNLogBridge.LogError("[AutoLock] Poll: " + ex.Message);
            }

            return true;
        }

        // ================== POLL ==================

        // Block 8: SVNAutoLock.cs -> PollOnceAsync
        private async Task PollOnceAsync(SVNManager manager, CancellationToken token)
        {
            string expectedRoot = SvnRunner.ForceCleanPath(manager.WorkingDir);
            if (string.IsNullOrEmpty(expectedRoot)) return;
            if (!string.Equals(NormalizeRoot(expectedRoot), Volatile.Read(ref _enabledRoot), StringComparison.OrdinalIgnoreCase))
                return;

            try
            {
                if (!Directory.Exists(expectedRoot)) return;
            }
            catch
            {
                return;
            }

            string statusOutput = await RunWithTimeoutAsync(
                // FIX: bez --no-ignore. Zmodyfikowany plik wersjonowany pokazuje sie
                // jako M takze bez tej flagi, a skan ignorowanych folderow Unity
                // co 15 s byl najciezsza czescia polla.
                ct => SvnRunner.RunAsync("status", expectedRoot, token: ct),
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
            catch (Exception ex)
            {
                // FIX P0: bez listy needs-lock NIE lockujemy niczego.
                // Wczesniej protectedSet zostawal null i lockowaly sie WSZYSTKIE zmodyfikowane pliki.
                LogThrottled(ref _lastErrorLogUtc,
                    "<color=#8B0000>[AutoLock] Protected list unavailable - skipping poll.</color>");
                SVNLogBridge.LogError("[AutoLock] Protected list: " + ex.Message);
                return;
            }

            // FIX P0: pusta lista = brak plikow needs-lock albo blad pobrania.
            // W obu wypadkach AutoLock nie ma prawa niczego lockowac.
            if (protectedSet == null || protectedSet.Count == 0)
                return;

            if (!IsSameProjectRoot(manager, expectedRoot)) return;

            var lockModule = manager.GetModule<SVNLock>();
            var lockCache = manager.LockCache;
            if (lockModule == null || lockCache == null)
            {
                LogThrottled(ref _lastErrorLogUtc,
                    "<color=#8B0000>[AutoLock] Lock module/cache unavailable - skipping poll.</color>");
                return;
            }

            if (!lockCache.IsValid())
            {
                try
                {
                    var refreshResult = await lockModule.RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    if (!refreshResult.Succeeded)
                    {
                        LogThrottled(ref _lastErrorLogUtc,
                            "<color=#8B0000>[AutoLock] Lock cache unavailable — skipping this poll (will retry).</color>");
                        return;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    LogThrottled(ref _lastErrorLogUtc,
                        "<color=#8B0000>[AutoLock] Lock cache refresh failed — skipping poll.</color>");
                    SVNLogBridge.LogError("[AutoLock] Lock cache refresh: " + ex.Message);
                    return;
                }
            }

            if (!IsSameProjectRoot(manager, expectedRoot)) return;

            string me = (manager.CurrentUserName ?? "").Trim();
            if (string.IsNullOrEmpty(me) ||
                me.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
                me.Equals("Detecting...", StringComparison.OrdinalIgnoreCase))
            {
                LogThrottled(ref _lastErrorLogUtc,
                    "<color=#8B0000>[AutoLock] SVN user unknown - skipping poll.</color>");
                return;
            }
            var toLock = new List<string>();
            int foreign = 0;

            // FIX: cache czytamy PONOWNIE po refreshu (instancja mogla zostac podmieniona przy zmianie projektu).
            IDictionary<string, SVNLockDetails> locksDict = manager.LockCache?.Locks;
            if (locksDict == null)
                return;

            foreach (var p in modified)
            {
                string normPath = NormalizePath(p, expectedRoot);
                if (!protectedSet.Contains(normPath))
                    continue;

                if (locksDict.TryGetValue(normPath, out var info))
                {
                    string owner = (info?.Owner ?? "").Trim();
                    if (owner.Equals(me, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // FIX: cudzy LUB nieznany owner = nie ruszamy.
                    foreign++;
                    continue;
                }
                toLock.Add(p);
            }

            if (toLock.Count == 0)
            {
                if (foreign > 0)
                    LogThrottled(ref _lastOtherLockLogUtc,
                        $"<color=#8B0000>[AutoLock] {foreign} modified file(s) locked by someone else. " +
                        "Use Steal in the Locks panel if you really need them.</color>");
                return;
            }

            if (manager.IsProcessing || manager.IsUpdateRunning)
                return;

            int lockedCount = 0;
            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_lock_{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllLinesAsync(targetsFile, toLock, new UTF8Encoding(false), token).ConfigureAwait(false);
                if (!IsSameProjectRoot(manager, expectedRoot)) return;

                try
                {
                    await RunWithTimeoutAsync(
                        ct => SvnRunner.RunAsync($"lock --targets {QuoteArg(targetsFile)}", expectedRoot, token: ct),
                        token).ConfigureAwait(false);
                    lockedCount = toLock.Count;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    SVNLogBridge.LogError("[AutoLock] Batch lock: " + ex.Message);
                    if (toLock.Count <= 25)
                    {
                        foreach (string p in toLock)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!IsSameProjectRoot(manager, expectedRoot)) return;
                            try
                            {
                                await RunWithTimeoutAsync(
                                    ct => SvnRunner.RunAsync($"lock {QuoteArg(p)}", expectedRoot, token: ct),
                                    token, 15000).ConfigureAwait(false);
                                lockedCount++;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception fileEx)
                            {
                                SVNLogBridge.LogError("[AutoLock] Lock single: " + fileEx.Message);
                            }
                        }
                    }
                    if (lockedCount == 0)
                    {
                        LogThrottled(ref _lastErrorLogUtc,
                            "<color=#8B0000>[AutoLock] Lock failed — will retry automatically.</color>");
                    }
                }

                if (lockedCount > 0)
                    LogToLockPanel($"<color=green>[AutoLock] Locked {lockedCount} file(s).</color>");

                SVNStatus.ClearLockCache();
                var freshLockModule = manager.GetModule<SVNLock>();
                if (freshLockModule != null)
                {
                    try { await freshLockModule.RefreshLockCacheAsync(true, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                string rootSnapshot = expectedRoot;
                EnqueueOnMainThread(() =>
                {
                    if (!string.Equals(NormalizeRoot(manager.WorkingDir),
                            NormalizeRoot(rootSnapshot), StringComparison.OrdinalIgnoreCase))
                        return;
                    manager.GetModule<SVNStatus>()?.RefreshVisibleUIOnly();
                });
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

                string p = line.Substring(8);
                if (string.IsNullOrWhiteSpace(p)) continue;

                modified.Add(p.Replace('\\', '/'));
            }

            return modified.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static async Task<T> RunWithTimeoutAsync<T>(
            Func<CancellationToken, Task<T>> op,
            CancellationToken outerToken,
            int timeoutMs = SvnTimeoutMs)
        {
            using var timeoutCts = new CancellationTokenSource(timeoutMs);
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
            (path ?? "").Trim().Trim('"', '\'').Replace('\\', '/').Trim().TrimEnd('/');

        private static string NormalizePath(string path, string workingDir)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";

            string root = NormalizeRoot(workingDir);
            path = path.Replace('\\', '/');

            if (!string.IsNullOrEmpty(root))
            {
                if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return "";
                if (path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                    path = path.Substring(root.Length + 1);
                else if (Path.IsPathRooted(path) || path.IndexOf(':') >= 0)
                    return "";
            }

            var segments = new List<string>();
            foreach (string segment in path.Split('/'))
            {
                if (string.IsNullOrEmpty(segment) || segment == ".") continue;
                segments.Add(segment);
            }
            return string.Join("/", segments);
        }

        private static string QuoteArg(string value)
        {
            string v = (value ?? "").Replace("\r", " ").Replace("\n", " ");
            var sb = new StringBuilder(v.Length + 2);
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in v)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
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
                try { action(); }
                catch (Exception ex) { SVNLogBridge.LogError("[AutoLock] Main-thread action: " + ex.Message); }
                return;
            }
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _disposed) != 0 || SVNLogBridge.IsShuttingDown) return;
                try { action(); }
                catch (Exception ex) { SVNLogBridge.LogError("[AutoLock] Main-thread action: " + ex.Message); }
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
            Volatile.Write(ref _enabledRoot, null);
            StopLoop();
            InvalidateProtectedCache();

            if (svnManager != null)
            {
                svnManager.OnProjectChanged -= OnProjectChangedHandler;
                svnManager.OnRepositoryStateChanged -= InvalidateProtectedCache;
            }

            GC.SuppressFinalize(this);
        }

        private void InvalidateProtectedCache()
        {
            Interlocked.Increment(ref _protectedCacheGeneration);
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
                    "<color=#8B0000>[AutoLock] Project changed mid-poll — aborting this iteration.</color>");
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
            int generationAtStart = Volatile.Read(ref _protectedCacheGeneration);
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
                    .Select(p => NormalizePath(p, root))
                    .Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            lock (_protectedCacheGate)
            {
                if (Volatile.Read(ref _protectedCacheGeneration) == generationAtStart)
                {
                    _cachedProtectedPaths = set;
                    _cachedProtectedRoot = normRoot;
                    _protectedCacheUtc = DateTime.UtcNow;
                }
            }

            return new HashSet<string>(set, StringComparer.OrdinalIgnoreCase);
        }
    }
}
