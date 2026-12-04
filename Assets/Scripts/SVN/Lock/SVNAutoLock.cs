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
    /// <summary>
    /// MODUŁ: AutoLock — automatyczne lockowanie zapisanych plików.
    ///
    /// === FIX P2 (timeout): RunWithTimeoutAsync przyjmuje Func<CancellationToken, Task<T>>.
    /// Linked CTS (outer + 60s) przekazywany do SVN. Timeout NAPRAWDĘ anuluje
    /// svn.exe (przez SvnRunner.RunAsync(token) → Kill na cancel). Poprzednio
    /// Task.WhenAny tylko przestawał czekać, SVN leciał dalej.
    ///
    /// === FIX P2 (token propagation): każdy svn call dostaje token pętli:
    ///   - status → SvnRunner.RunAsync z token
    ///   - lock   → SvnRunner.RunAsync z token
    ///
    /// === FIX P2 (stale lock cache): przed decyzją "cudzy lock" → jeśli cache
    /// nieważny, RefreshLockCacheAsync(true). Fail refresh → skip poll,
    /// retry następny cykl. Nie decydujemy o cudzych lockach na starych danych.
    ///
    /// === FIX P2 (race project switch): capture expectedRoot, sprawdzenie
    /// przed lock — jeśli WorkingDir się zmienił, abort iteration.
    /// </summary>
    public class SVNAutoLock : SVNBase, IDisposable
    {
        // ================== KONFIGURACJA ==================
        private const int FlagCheckMs = 500;
        private const int FastTriggerCooldownMs = 5000;
        private const int FallbackIntervalMs = 15000;
        private const int SvnTimeoutMs = 60000;
        private const int BusyWaitMaxMs = 15000;
        private const int LogThrottleMs = 60000;

        private int _enabledFlag;
        private int _loopRunning;
        private CancellationTokenSource _loopCts;
        private int _disposed;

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
            if (project == null || string.IsNullOrEmpty(project.workingDir)) return;

            string dir = project.workingDir;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                string current = svnManager?.WorkingDir?.Replace('\\', '/').TrimEnd('/');
                string target = dir.Replace('\\', '/').TrimEnd('/');
                if (!string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
                    return;

                if (svnUI?.LockDisplayArea != null)
                    SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, "", append: false);

                bool persisted = LoadPersisted(dir);
                if (Enabled != persisted)
                    Enabled = persisted;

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
                Interlocked.Exchange(ref _enabledFlag, value ? 1 : 0);
                if (value) StartLoop();
                else SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _loopCts, null));

                Persist(value);
            }
        }

        // ================== PERSYSTENCJA ==================

        private static string PrefsKey(string workingDir) =>
            "SVN_AutoLock_" + (workingDir ?? "").Replace('\\', '/').TrimEnd('/').ToUpperInvariant();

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
                    PlayerPrefs.Save();
                }
                else
                {
                    string snapshot = dir;
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        PlayerPrefs.SetInt(PrefsKey(snapshot), value ? 1 : 0);
                        PlayerPrefs.Save();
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
            if (Interlocked.Exchange(ref _loopRunning, 1) == 1) return;

            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _loopCts, null));

            var newCts = new CancellationTokenSource();
            _loopCts = newCts;
            var token = newCts.Token;

            _ = Task.Run(() => LoopAsync(token));
        }

        private async Task LoopAsync(CancellationToken token)
        {
            DateTime lastFallbackUtc = DateTime.UtcNow;

            try
            {
                while (Enabled && !token.IsCancellationRequested)
                {
                    bool diskActivity = svnManager.DiskChangesDetected;
                    bool fallbackDue = (DateTime.UtcNow - lastFallbackUtc).TotalMilliseconds >= FallbackIntervalMs;

                    if ((diskActivity || fallbackDue) && CooldownPassed())
                    {
                        bool ran = await TryPollAsync(token).ConfigureAwait(false);
                        if (ran)
                            lastFallbackUtc = DateTime.UtcNow;
                    }

                    try { await Task.Delay(FlagCheckMs, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                Interlocked.Exchange(ref _loopRunning, 0);
                if (Enabled) StartLoop();
            }
        }

        private bool CooldownPassed() =>
            (DateTime.UtcNow - _lastPollUtc).TotalMilliseconds >= FastTriggerCooldownMs;

        private async Task<bool> TryPollAsync(CancellationToken token)
        {
            int waited = 0;
            while ((svnManager.IsProcessing || svnManager.IsUpdateRunning) && waited < BusyWaitMaxMs)
            {
                try { await Task.Delay(500, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
                waited += 500;
            }

            if (svnManager.IsProcessing || svnManager.IsUpdateRunning)
                return false;

            _lastPollUtc = DateTime.UtcNow;

            try
            {
                await PollOnceAsync(token).ConfigureAwait(false);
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
                LogThrottled(ref _lastErrorLogUtc, $"<color=#8B0000>>[AutoLock] {ex.Message}</color>");
            }

            return true;
        }

        // ================== POLL ==================

        private async Task PollOnceAsync(CancellationToken token)
        {
            // === FIX P2 (race project switch): capture root; abort jeśli się zmieni.
            string expectedRoot = SvnRunner.ForceCleanPath(svnManager.WorkingDir);
            if (string.IsNullOrEmpty(expectedRoot) || !Directory.Exists(expectedRoot)) return;

            // === FIX P2 (token): RunAsync z token → SVN anulowalne przez timeout.
            // Poprzednio GetFullStatusDictionaryAsync (bez token) — SVN leciał dalej.
            string statusOutput = await RunWithTimeoutAsync(
                async ct => await SvnRunner.RunAsync("status --no-ignore", expectedRoot, token: ct).ConfigureAwait(false),
                token).ConfigureAwait(false);

            if (string.IsNullOrEmpty(statusOutput)) return;

            var modified = ParseModifiedFiles(statusOutput);
            if (modified.Count == 0) return;

            // === FIX P2 (stale cache): odśwież cache locków PRZED decyzją "cudzy".
            // Fail refresh → skip poll (nie decydujemy na starych danych).
            var lockModule = svnManager.GetModule<SVNLock>();
            if (lockModule != null && !svnManager.LockCache.IsValid())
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
                        $"<color=#8B0000>>[AutoLock] Lock cache refresh failed — skipping poll: {ex.Message}</color>");
                    return;
                }
            }

            string me = (svnManager.CurrentUserName ?? "").Trim();
            var toLock = new List<string>();
            int foreign = 0;

            foreach (var p in modified)
            {
                if (svnManager.LockCache.Locks.TryGetValue(NormalizePath(p), out var info))
                {
                    string owner = (info.Owner ?? "").Trim();
                    if (owner.Equals(me, StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreign++;
                    continue;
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

            // === FIX P2 (race project switch): sprawdź root przed lock.
            string currentRoot = SvnRunner.ForceCleanPath(svnManager.WorkingDir);
            if (!string.Equals(expectedRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
            {
                LogThrottled(ref _lastErrorLogUtc,
                    "<color=#8B0000>>[AutoLock] Project changed mid-poll — aborting this iteration.</color>");
                return;
            }

            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_lock_{Guid.NewGuid():N}.txt");
            await File.WriteAllLinesAsync(targetsFile, toLock, new UTF8Encoding(false), token).ConfigureAwait(false);
            try
            {
                // === FIX P2 (token): lock też z tokenem — anulowalny.
                await RunWithTimeoutAsync(
                    async ct => await SvnRunner.RunAsync($"lock --targets \"{targetsFile}\"", expectedRoot, token: ct).ConfigureAwait(false),
                    token).ConfigureAwait(false);

                LogToLockPanel($"<color=green>[AutoLock] Locked {toLock.Count} file(s): " +
                               $"{string.Join(", ", toLock.Select(Path.GetFileName))}</color>");

                SVNStatus.ClearLockCache();
                _ = svnManager.GetModule<SVNLock>()?.RefreshLockCacheAsync(true);
                PostToMainThread(() => svnManager.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
            }
            finally
            {
                try { if (File.Exists(targetsFile)) File.Delete(targetsFile); } catch { }
            }
        }

        // ================== POMOCNICZE ==================

        /// <summary>
        /// === FIX P2: inline parse zamiast GetFullStatusDictionaryAsync
        /// (metoda nie przyjmuje tokenu). Wyciągamy tylko M-files.
        /// </summary>
        private static List<string> ParseModifiedFiles(string statusOutput)
        {
            var modified = new List<string>();
            if (string.IsNullOrEmpty(statusOutput)) return modified;

            foreach (var raw in statusOutput.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length < 9) continue;

                char contentStatus = line[0];
                char propertyStatus = line[1];

                // 'M' w kolumnie treści = real modified content.
                // Property-only mod ( ' M') NIE lockujemy — AutoLock to content-trigger.
                if (contentStatus != 'M') continue;

                string p = line.Substring(8).Trim();
                if (string.IsNullOrWhiteSpace(p)) continue;

                // Pomiń znaki kontrolne (sporadyczne w svn output).
                p = new string(p.Where(c => !char.IsControl(c) && c != '\u00A0').ToArray()).Trim();
                if (string.IsNullOrWhiteSpace(p)) continue;

                modified.Add(p.Replace('\\', '/'));
            }

            return modified;
        }

        /// <summary>
        /// === FIX P2: Func<CancellationToken, Task<T>>. Linked CTS (outer + 60s)
        /// przekazywany do op. Timeout NAPRAWDĘ anuluje SVN (przez SvnRunner token).
        /// Brak Task.WhenAny → brak leaked delay task. Brak race "op się kończy
        /// w trakcie delay".
        /// </summary>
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
                // Timeout (a nie outer cancel) → TimeoutException dla logu.
                throw new TimeoutException();
            }
        }

        private void LogThrottled(ref DateTime lastUtc, string message)
        {
            if ((DateTime.UtcNow - lastUtc).TotalMilliseconds < LogThrottleMs) return;
            lastUtc = DateTime.UtcNow;
            LogToLockPanel(message);
        }

        private string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";

            string root = svnManager.WorkingDir?.Replace("\\", "/").TrimEnd('/') ?? "";
            path = path.Replace("\\", "/");

            if (!string.IsNullOrEmpty(root) &&
                path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(root.Length + 1);
            }
            return path.TrimStart('/');
        }

        private void LogToLockPanel(string message, bool append = true)
        {
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (svnUI?.LockDisplayArea != null)
                    SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, message, append: append);
                else
                    SVNLogBridge.LogLine(message, append);
            });
        }

        // ================== DISPOSE ==================

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            Interlocked.Exchange(ref _enabledFlag, 0);
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _loopCts, null));

            if (svnManager != null)
                svnManager.OnProjectChanged -= OnProjectChangedHandler;
        }
    }
}