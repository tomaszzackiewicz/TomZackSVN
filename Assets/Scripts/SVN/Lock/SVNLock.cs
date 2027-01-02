using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SVN.Core
{
    /// <summary>
    /// MODUŁ: Locki SVN (svn:needs-lock + svn lock/unlock/steal).
    ///
    /// === FIX P0: unlock BEZ --force w UnlockSingleFileAsync, ToggleLockSingleItem
    /// (unlock path), UnlockAll. --force zrywał cudze locki przy race UI↔serwer
    /// (cache mówił "moje", serwer już wiedział "cudze"). Teraz: serwer egzekwuje,
    /// dostajemy "locked by X" i raportujemy. --force pozostał TYLKO w StealLockAsync
    /// (świadoma, jawna operacja "przejmij lock").
    ///
    /// === FIX P1: RefreshLockCacheAsync - shared in-flight Task. Poprzednio
    /// _isRefreshingLocksFlag + early-return → concurrent caller myślał że cache
    /// jest świeży, a był stary. Teraz: await tego samego Taska, wynik
    /// (Succeeded / FromCache / Error) zwracany przez LockRefreshResult.
    ///
    /// === FIX P1: GetDetailedLocks zwraca null przy błędzie (XML parse / network)
    /// zamiast pustej listy. RefreshLockCacheAsync przy null NIE wywołuje
    /// ReplaceAll → nie czyści cache przy awarii. Callery sprawdzają null.
    ///
    /// === FIX P2: ReadLockComment() przeniesione PRZED pierwszy await
    /// (LockSingleFileAsync, StealLockAsync, ToggleLockSingleItem) - TMP_InputField.text
    /// czyta tylko z main thread.
    ///
    /// === FIX P2: IsAlreadyLockedError - usunięte E200009 (illegal target,
    /// nie "already locked"); dodane W160035, E160035, E160037.
    ///
    /// === FIX: FetchRemoteStatusAsync - shared in-flight Task per root.
    /// RefreshLocksSafe woła GetDetailedLocks bezpośrednio, więc samo
    /// _activeRefreshTask nie wystarczało: update kliknięty w trakcie
    /// fetchu locków robił drugi status --xml -u. Teraz drugi caller
    /// dołącza do trwającego fetchu, a JoinActiveRemoteStatusAsync
    /// widzi go też przed zapisaniem snapshotu.
    /// </summary>
    public class SVNLock : SVNBase
    {
        // FIX: zadnych timeoutow na komendach SVN. Operacja konczy sie sama
        // albo przez anulowanie tokenem (zmiana projektu / zamkniecie aplikacji).

        private readonly int _mainThreadId;
        private int _processingFlag;
        private const int StartupLockDelaySeconds = 5;
        private readonly DateTime _createdUtc;
        private int _startupDeferralDone;

        // === P1 FIX: shared refresh task.
        private Task<LockRefreshResult> _activeRefreshTask;
        private Task<RemoteStatusSnapshot> _activeRemoteStatusTask;
        private string _activeRemoteStatusRoot;
        private readonly object _refreshGate = new();
        private DateTime _activeRemoteStatusStartedUtc;

        // FIX: snapshot zdalnego statusu ma 10 sekund reuzycia poza
        // operacjami lock i unlock. Drugi lock-fetch startowal zaraz
        // po pierwszym, bo po zakonczeniu fetchu nikt nie uzywal
        // zapisanego snapshotu. Operacje mutujace trzymaja
        // _processingFlag, wiec ich refresh zawsze pobiera swieze dane.
        private const int RemoteStatusReuseSeconds = 10;

        // FIX: fetch trwa okolo 5,6 s, head-probe okolo 3,1 s.
        // Gdy fetch jest mlodszy niz ten prog, probe rownolegle
        // konczy sie przed fetchem i join tylko doklada czekanie.
        // Prog jest nizszy niz punkt rownowagi 2,5 s, bo rownolegle
        // polaczenia SSH konkuruja ze soba.
        private const int JoinProbeThresholdMs = 1900;

        public SVNLock(SVNUI svnUI, SVNManager svnManager)
    : base(svnUI, svnManager)
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _createdUtc = DateTime.UtcNow;
        }

        // =====================================================================
        // LockRefreshResult - wynik RefreshLockCacheAsync.
        // =====================================================================
        public struct LockRefreshResult
        {
            public bool Succeeded;
            public bool FromCache;
            public string Error;
            public int LockCount;

            public static LockRefreshResult Ok(int count) =>
                new LockRefreshResult { Succeeded = true, LockCount = count };
            public static LockRefreshResult Cached(int count) =>
                new LockRefreshResult { Succeeded = true, FromCache = true, LockCount = count };
            public static LockRefreshResult Fail(string error) =>
                new LockRefreshResult { Succeeded = false, Error = error ?? "unknown" };
        }

        // =====================================================================
        // PUBLIC API
        // =====================================================================

        public void LockAllModified() => LockModifiedButton();

        public void RefreshStealPanel(LockPanel panel)
            => ShowAllLocksButton();

        public async void LockModifiedButton()
        {
            try { await LockModified().ConfigureAwait(false); }
            catch (Exception ex) { LogToLockPanel($"<color=red>[Lock Error]: {SanitizeForLog(ex.Message)}</color>"); }
        }

        public async void ShowAllLocksButton()
        {
            try { await ShowAllLocks().ConfigureAwait(false); }
            catch (Exception ex) { LogToLockPanel($"<color=red>[Locks Error]: {SanitizeForLog(ex.Message)}</color>"); }
        }

        public async void UnlockAllButton()
        {
            try { await UnlockAll().ConfigureAwait(false); }
            catch (Exception ex) { LogToLockPanel($"<color=red>[Unlock Error]: {SanitizeForLog(ex.Message)}</color>"); }
        }

        public async void CleanupLocksButton()
        {
            try { await CleanupLocks().ConfigureAwait(false); }
            catch (Exception ex) { LogToLockPanel($"<color=red>[Cleanup Error]: {SanitizeForLog(ex.Message)}</color>"); }
        }

        // =====================================================================
        // UI LOG & MAIN THREAD DISPATCH
        // =====================================================================

        private void PostToMainThread(Action action)
        {
            if (action == null || SVNLogBridge.IsShuttingDown)
                return;

            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
            {
                action();
                return;
            }

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!SVNLogBridge.IsShuttingDown)
                    action();
            });
        }

        private void LogToLockPanel(string message, bool append = true)
        {
            PostToMainThread(() =>
            {
                if (svnUI?.LockDisplayArea != null)
                {
                    SVNLogBridge.UpdateUIField(
                        svnUI.LockDisplayArea,
                        message,
                        append: append);
                }
                else
                {
                    SVNLogBridge.LogLine(message, append);
                }
            });
        }

        private static string SanitizeForLog(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0) return text;
            return text.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private static string QuoteArg(string value) =>
            $"\"{(value ?? "").Replace("\"", "\\\"")}\"";

        // =====================================================================
        // PROCESSING GUARD
        // =====================================================================

        private bool TryEnterProcessing()
        {
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1)
                return false;

            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        // =====================================================================
        // LOCK MODIFIED
        // =====================================================================

        public async Task LockModified(CancellationToken token = default)
        {
            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return;

            if (!TryEnterProcessing())
                return;

            LogToLockPanel("<b>[Lock]</b> Scanning for modified files (M)...", append: false);

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root, false)
                    .ConfigureAwait(false);

                var modifiedFiles = statusDict
                    .Where(x => string.Equals(x.Value.status, "M", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Key)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => MakeAbsolutePath(x, root))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (modifiedFiles.Count == 0)
                {
                    LogToLockPanel("<color=yellow>No modified files (M) found to lock.</color>");
                    return;
                }

                var currentServerLocks = await GetDetailedLocks(root, token).ConfigureAwait(false);
                HashSet<string> alreadyLockedPaths;
                if (currentServerLocks == null)
                {
                    LogToLockPanel("<color=#FFAA00>[Lock] svn status -u failed - cannot verify existing locks. Attempting lock anyway; already-locked files will be reported by SVN.</color>");
                    alreadyLockedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    alreadyLockedPaths = new HashSet<string>(
                        currentServerLocks
                            .Where(l => l != null && !string.IsNullOrWhiteSpace(l.FullPath))
                            .Select(l => NormalizePath(l.FullPath, root)),
                        StringComparer.OrdinalIgnoreCase);
                }

                var filesToLock = modifiedFiles
                    .Where(f => !alreadyLockedPaths.Contains(NormalizePath(f, root)))
                    .ToList();

                if (filesToLock.Count == 0)
                {
                    LogToLockPanel("<color=yellow>All modified files are already locked.</color>");
                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                    return;
                }

                LogToLockPanel($"Locking {filesToLock.Count} new file(s)...");

                string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_lock_{Guid.NewGuid():N}.txt");
                try
                {
                    await File.WriteAllLinesAsync(targetsFile, filesToLock, new UTF8Encoding(false), token)
                        .ConfigureAwait(false);

                    await SvnRunner.RunAsync($"lock --targets {QuoteArg(targetsFile)}", root, token: token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    TryDeleteFile(targetsFile);
                }

                LogToLockPanel("<color=green>Locking completed successfully.</color>");

                if (svnManager != null)
                {
                    svnManager.DiskChangesDetected = true;
                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);

                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);

                    await svnManager.RefreshStatus().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel("<color=#8B0000>[Lock] Operation cancelled.</color>");
            }
            catch (Exception ex)
            {
                if (IsAlreadyLockedError(ex))
                {
                    LogToLockPanel("<color=yellow>Some files are already locked.</color>");
                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                }
                else
                {
                    LogToLockPanel($"<color=#FFAA00>Lock Error:</color> {SanitizeForLog(ex.Message)}");
                }
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // UNLOCK ALL MY LOCKS
        // =====================================================================

        public async Task UnlockAll(CancellationToken token = default)
        {
            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return;

            if (!TryEnterProcessing())
                return;

            LogToLockPanel("<b>[Unlock]</b> Releasing your locks...", append: false);

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                var allLocks = await GetDetailedLocks(root, token).ConfigureAwait(false);
                if (allLocks == null)
                {
                    LogToLockPanel("<color=#991B1B>[Unlock] svn status -u failed, cannot identify your locks. Aborted.</color>");
                    return;
                }

                string currentUser = (svnManager?.CurrentUserName ?? "").Trim();
                if (string.IsNullOrWhiteSpace(currentUser))
                {
                    LogToLockPanel("<color=#991B1B>[Unlock] Current user unknown, cannot identify your locks. Aborted.</color>");
                    return;
                }

                var myRelPaths = allLocks
                    .Where(l => l != null &&
                                !string.IsNullOrWhiteSpace(l.Owner) &&
                                l.Owner.Trim().Equals(currentUser, StringComparison.OrdinalIgnoreCase))
                    .Select(l => NormalizePath(
                        !string.IsNullOrWhiteSpace(l.Path) ? l.Path : l.FullPath, root))
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (myRelPaths.Count == 0)
                {
                    LogToLockPanel("You do not own any locked files.");
                    return;
                }

                int successCount = 0;
                int foreignCount = 0;
                int failedCount = 0;
                var unresolved = new List<string>();

                // FIX: locki bez lokalnego node'a (plik usuniety lokalnie)
                // nie ida do batcha. Batch unlock wywala sie na E155010
                // i dopiero fallback per plik + weryfikacja je zwalnia,
                // co kosztuje kilka dodatkowych komend SVN. Te sciezki
                // ida od razu do unresolved: weryfikacja wlasciciela
                // na serwerze i zwolnienie po URL.
                var localRelPaths = new List<string>();
                foreach (string rel in myRelPaths)
                {
                    string abs = MakeAbsolutePath(rel, root);
                    if (File.Exists(abs) || Directory.Exists(abs))
                        localRelPaths.Add(rel);
                    else
                        unresolved.Add(rel);
                }

                if (unresolved.Count > 0)
                    LogToLockPanel(
                        $"<color=#FFAA00>[Unlock] {unresolved.Count} own lock(s) without local node, " +
                        "releasing by URL after server verification.</color>");

                if (localRelPaths.Count > 0)
                {
                    string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_unlock_{Guid.NewGuid():N}.txt");
                    try
                    {
                        var absolutePaths = localRelPaths
                            .Select(rel => MakeAbsolutePath(rel, root))
                            .ToList();

                        await File.WriteAllLinesAsync(targetsFile, absolutePaths, new UTF8Encoding(false), token)
                            .ConfigureAwait(false);

                        try
                        {
                            string batchOutput = await SvnRunner.RunAsync(
                                    $"unlock --targets {QuoteArg(targetsFile)}", root, token: token)
                                .ConfigureAwait(false);

                            if (ContainsUnlockWarning(batchOutput))
                            {
                                unresolved.AddRange(localRelPaths);
                            }
                            else
                            {
                                successCount = localRelPaths.Count;
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception batchEx)
                        {
                            LogToLockPanel("<color=#FFAA00>[Unlock] Batch failed, retrying per-file.</color>");
                            LogToLockPanel($"<color={SVNColors.Dim}>SVN: {SanitizeForLog(batchEx.Message)}</color>");

                            foreach (string rel in localRelPaths)
                            {
                                token.ThrowIfCancellationRequested();
                                string abs = MakeAbsolutePath(rel, root);
                                try
                                {
                                    string output = await SvnRunner.RunAsync(
                                            $"unlock {QuoteArg(abs)}", root, token: token)
                                        .ConfigureAwait(false);

                                    if (ContainsUnlockWarning(output))
                                        unresolved.Add(rel);
                                    else
                                        successCount++;
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex) when (IsForeignLockError(ex))
                                {
                                    string owner = ExtractLockOwnerFromError(ex.Message);
                                    LogToLockPanel(
                                        $"<color=#8B0000>[Unlock]</color> {SanitizeForLog(rel)} " +
                                        $"now locked by {SanitizeForLog(owner ?? "another user")}, skipped.");
                                    foreignCount++;
                                }
                                catch (Exception)
                                {
                                    unresolved.Add(rel);
                                }
                            }
                        }
                    }
                    finally
                    {
                        TryDeleteFile(targetsFile);
                    }
                }

                if (unresolved.Count > 0)
                {
                    var freshLocks = await GetDetailedLocks(root, token).ConfigureAwait(false);
                    if (freshLocks == null)
                    {
                        failedCount += unresolved.Count;
                        LogToLockPanel(
                            $"<color=#991B1B>[Unlock] Cannot verify {unresolved.Count} lock(s) on server, left as failed.</color>");
                    }
                    else
                    {
                        var freshByRel = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var l in freshLocks)
                        {
                            if (l == null) continue;
                            string rel = NormalizePath(
                                !string.IsNullOrWhiteSpace(l.Path) ? l.Path : l.FullPath, root);
                            if (string.IsNullOrWhiteSpace(rel)) continue;
                            if (!freshByRel.ContainsKey(rel))
                                freshByRel[rel] = (l.Owner ?? "").Trim();
                        }

                        foreach (string rel in unresolved)
                        {
                            token.ThrowIfCancellationRequested();

                            if (!freshByRel.TryGetValue(rel, out string owner))
                            {
                                successCount++;
                                continue;
                            }

                            if (!owner.Equals(currentUser, StringComparison.OrdinalIgnoreCase))
                            {
                                LogToLockPanel(
                                    $"<color=#8B0000>[Unlock]</color> {SanitizeForLog(rel)} " +
                                    $"now locked by {SanitizeForLog(owner.Length > 0 ? owner : "another user")}, skipped.");
                                foreignCount++;
                                continue;
                            }

                            try
                            {
                                bool ok = await TryForceUnlockOwnLockAsync(
                                        root, rel, MakeAbsolutePath(rel, root), token)
                                    .ConfigureAwait(false);

                                if (ok)
                                {
                                    successCount++;
                                    LogToLockPanel(
                                        $"<color=green>[Unlock]</color> {SanitizeForLog(rel)} " +
                                        "released (own lock, no local node/token).");
                                }
                                else
                                {
                                    failedCount++;
                                    LogToLockPanel(
                                        $"<color=#991B1B>[Unlock]</color> {SanitizeForLog(rel)} " +
                                        "could not build repository URL, lock left on server.");
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) when (IsForeignLockError(ex))
                            {
                                foreignCount++;
                            }
                            catch (Exception ex) when (IsNotLockedError(ex))
                            {
                                successCount++;
                            }
                            catch (Exception ex)
                            {
                                failedCount++;
                                LogToLockPanel(
                                    $"<color=#991B1B>[Unlock]</color> {SanitizeForLog(rel)}: {SanitizeForLog(ex.Message)}");
                            }
                        }
                    }
                }

                LogToLockPanel(
                    $"<color=green>Released {successCount} lock(s).</color>" +
                    (foreignCount > 0 ? $" <color=#8B0000>({foreignCount} taken by others, skipped)</color>" : "") +
                    (failedCount > 0 ? $" <color=#991B1B>({failedCount} failed)</color>" : ""));

                if (svnManager != null)
                {
                    svnManager.DiskChangesDetected = true;
                    SVNStatus.ClearLockCache();

                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);
                }

                await ShowAllLocksCoreAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel("<color=#8B0000>[Unlock] Operation cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=#FFAA00>Error:</color> {SanitizeForLog(ex.Message)}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // SHOW ALL LOCKS
        // =====================================================================

        public async Task ShowAllLocks(CancellationToken token = default)
        {
            if (!TryEnterProcessing())
                return;

            try
            {
                await ShowAllLocksCoreAsync(token).ConfigureAwait(false);
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task ShowAllLocksCoreAsync(CancellationToken token = default)
        {
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
                return;

            LogToLockPanel("<b><color=#8B0000>[Locks]</color> Fetching Repository Status...</b>", append: false);

            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

            var locks = await GetDetailedLocks(root, token).ConfigureAwait(false);
            if (locks == null)
            {
                LogToLockPanel("<color=#991B1B>[Locks] svn status -u failed - cannot fetch server locks.</color>");
                return;
            }

            var sb = new StringBuilder("<b>Active Repository Locks:</b>\n----------------------------------\n");

            if (locks.Count == 0)
            {
                sb.Append("<color=yellow>No active locks found on server.</color>\n");
            }
            else
            {
                string currentUser = (svnManager?.CurrentUserName ?? "").Trim();

                foreach (var lockItem in locks)
                {
                    bool isMe = !string.IsNullOrWhiteSpace(currentUser) &&
                                (lockItem.Owner ?? "").Trim().Equals(currentUser, StringComparison.OrdinalIgnoreCase);

                    string color = isMe ? "#00FF00" : "#FF4444";
                    string prefix = isMe ? "[MINE]" : "[LOCKED]";

                    sb.Append($"<color={color}><b>{prefix}</b></color> {SanitizeForLog(lockItem.Path)}\n");
                    sb.Append($"   User: <color=yellow>{SanitizeForLog(lockItem.Owner)}</color>\n");
                    if (!string.IsNullOrEmpty(lockItem.Comment))
                        sb.Append($"   Comment: <i>\"{SanitizeForLog(lockItem.Comment)}\"</i>\n");
                    sb.Append("----------------------------------\n");
                }
            }

            LogToLockPanel(sb.ToString(), append: false);
        }

        // =====================================================================
        // GET DETAILED LOCKS
        // =====================================================================

        public async Task<List<SVNLockDetails>> GetDetailedLocks(string rootPath, CancellationToken token = default)
        {
            string cleanRoot = SvnRunner.ForceCleanPath(rootPath);
            if (string.IsNullOrWhiteSpace(cleanRoot))
                return null;

            var snapshot = await FetchRemoteStatusAsync(cleanRoot, token, "lock-fetch").ConfigureAwait(false);
            if (snapshot == null)
                return null;

            return ParseLocksFromXml(snapshot.Xml, cleanRoot, token);
        }

        public async Task<RemoteStatusSnapshot> FetchRemoteStatusAsync(
    string rootPath,
    CancellationToken token = default,
    string source = "remote-status")
        {
            string cleanRoot = SvnRunner.ForceCleanPath(rootPath);
            if (string.IsNullOrWhiteSpace(cleanRoot))
                return null;

            token.ThrowIfCancellationRequested();

            // FIX: dedup po zakonczeniu fetchu, nie tylko w trakcie.
            // Background i PostProcessStatus dostaja snapshot sprzed
            // kilku sekund zamiast drugiego statusu zdalnego.
            // Mutacje trzymaja _processingFlag i tu nie wchodza.
            if (Volatile.Read(ref _processingFlag) == 0 &&
                TryGetFreshRemoteStatus(
                    cleanRoot,
                    TimeSpan.FromSeconds(RemoteStatusReuseSeconds),
                    out var reusedSnapshot))
            {
                double ageMs = (DateTime.UtcNow - reusedSnapshot.FetchedUtc).TotalMilliseconds;
                SVNLogBridge.LogWarning(
                    $"[PERF] Remote status fetch reusing snapshot age={ageMs:F0} ms, caller={source}");
                return reusedSnapshot;
            }

            Task<RemoteStatusSnapshot> workTask;
            bool isOwner;

            lock (_refreshGate)
            {
                if (_activeRemoteStatusTask != null &&
                    !_activeRemoteStatusTask.IsCompleted &&
                    string.Equals(_activeRemoteStatusRoot, cleanRoot, StringComparison.OrdinalIgnoreCase))
                {
                    workTask = _activeRemoteStatusTask;
                    isOwner = false;
                }
                else
                {
                    workTask = Task.Run(() => DoFetchRemoteStatusAsync(cleanRoot, token, source));
                    _activeRemoteStatusTask = workTask;
                    _activeRemoteStatusRoot = cleanRoot;
                    _activeRemoteStatusStartedUtc = DateTime.UtcNow;
                    isOwner = true;
                }
            }

            if (!isOwner)
            {
                SVNLogBridge.LogWarning(
                    $"[PERF] Remote status fetch joining in-flight, caller={source}");
                var cancelSignal = Task.Delay(Timeout.Infinite, token);
                var completed = await Task.WhenAny(workTask, cancelSignal).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (completed != workTask)
                    return null;
            }

            try
            {
                return await workTask.ConfigureAwait(false);
            }
            finally
            {
                if (isOwner)
                {
                    lock (_refreshGate)
                    {
                        if (ReferenceEquals(_activeRemoteStatusTask, workTask))
                        {
                            _activeRemoteStatusTask = null;
                            _activeRemoteStatusRoot = null;
                            _activeRemoteStatusStartedUtc = default;
                        }
                    }
                }
            }
        }

        private async Task<RemoteStatusSnapshot> DoFetchRemoteStatusAsync(
            string cleanRoot,
            CancellationToken token,
            string source)
        {
            var startedUtc = DateTime.UtcNow;
            string xmlOutput;
            try
            {
                xmlOutput = await SvnRunner.RunAsync("status --xml -u", cleanRoot, token: token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SVNLogBridge.LogError("SVN remote status fetch failed: " + ex.Message);
                return null;
            }

            if (string.IsNullOrWhiteSpace(xmlOutput))
                return null;

            var snapshot = StoreRemoteStatusSnapshot(cleanRoot, xmlOutput, source);
            SVNLogBridge.LogWarning(
                $"[PERF] Remote status fetch source={source} " +
                $"run={(DateTime.UtcNow - startedUtc).TotalMilliseconds:F0} ms");
            return snapshot;
        }

        public async Task<RemoteStatusSnapshot> JoinActiveRemoteStatusAsync(
    string rootPath,
    CancellationToken token = default)
        {
            string cleanRoot = SvnRunner.ForceCleanPath(rootPath);
            if (string.IsNullOrWhiteSpace(cleanRoot))
                return null;

            token.ThrowIfCancellationRequested();

            // FIX: swiezy snapshot wygrywa z joinem. Wczesniej join
            // czekal na trwajacy fetch nawet przy snapshocie, ktory
            // po joinie i tak bylby zaakceptowany jako swiezy.
            if (TryGetFreshRemoteStatus(cleanRoot, TimeSpan.FromSeconds(30), out var fresh))
            {
                double ageMs = (DateTime.UtcNow - fresh.FetchedUtc).TotalMilliseconds;
                SVNLogBridge.LogWarning(
                    $"[PERF] Update estimation reusing remote status snapshot age={ageMs:F0} ms");
                return fresh;
            }

            Task<RemoteStatusSnapshot> activeFetch;
            string activeRoot;
            DateTime activeStartedUtc;
            lock (_refreshGate)
            {
                activeFetch = _activeRemoteStatusTask;
                activeRoot = _activeRemoteStatusRoot;
                activeStartedUtc = _activeRemoteStatusStartedUtc;
            }

            if (activeFetch != null &&
                !activeFetch.IsCompleted &&
                string.Equals(activeRoot, cleanRoot, StringComparison.OrdinalIgnoreCase))
            {
                double fetchAgeMs = activeStartedUtc == default
                    ? -1
                    : (DateTime.UtcNow - activeStartedUtc).TotalMilliseconds;

                // FIX: mlody fetch przegrywa z head-probe puszczonym
                // rownolegle. Zwracamy null, estymacja robi probe,
                // a gdy probe pokaze zmiany, FetchRemoteStatusAsync
                // dolaczy do tego samego fetchu.
                if (fetchAgeMs >= 0 && fetchAgeMs < JoinProbeThresholdMs)
                {
                    SVNLogBridge.LogWarning(
                        $"[PERF] Update estimation not joining remote status fetch " +
                        $"age={fetchAgeMs:F0} ms, probe in parallel");
                    return null;
                }

                SVNLogBridge.LogWarning(
                    $"[PERF] Update estimation joining in-flight remote status fetch " +
                    $"age={fetchAgeMs:F0} ms");
                var cancelSignal = Task.Delay(Timeout.Infinite, token);
                var completed = await Task.WhenAny(activeFetch, cancelSignal).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (completed != activeFetch)
                    return null;

                RemoteStatusSnapshot joinedFetch = null;
                try { joinedFetch = await activeFetch.ConfigureAwait(false); }
                catch { }

                token.ThrowIfCancellationRequested();
                if (joinedFetch != null &&
                    string.Equals(joinedFetch.Root, cleanRoot, StringComparison.OrdinalIgnoreCase))
                    return joinedFetch;

                return TryGetFreshRemoteStatus(cleanRoot, TimeSpan.FromSeconds(30), out var afterJoin)
                    ? afterJoin
                    : null;
            }

            Task<LockRefreshResult> active;
            lock (_refreshGate)
            {
                active = _activeRefreshTask;
            }

            if (active != null && !active.IsCompleted)
            {
                // FIX: refresh bez aktywnego fetchu to zwykle startup
                // deferral. Czekanie na niego to deferral plus caly
                // fetch, probe rownolegle zawsze wygrywa.
                SVNLogBridge.LogWarning(
                    "[PERF] Update estimation not joining lock refresh without active fetch, probe in parallel");
                return null;
            }

            lock (_refreshGate)
            {
                var last = _lastRemoteStatus;
                if (last != null)
                {
                    double ageMs = (DateTime.UtcNow - last.FetchedUtc).TotalMilliseconds;
                    bool rootMatch = string.Equals(last.Root, cleanRoot, StringComparison.OrdinalIgnoreCase);
                    SVNLogBridge.LogWarning(
                        $"[PERF] Remote status snapshot not reused age={ageMs:F0} ms, rootMatch={rootMatch}");
                }
            }

            return null;
        }

        public void InvalidateRemoteStatus()
        {
            lock (_refreshGate)
            {
                _lastRemoteStatus = null;
            }
        }

        public bool TryGetFreshRemoteStatus(
            string rootPath,
            TimeSpan maxAge,
            out RemoteStatusSnapshot snapshot)
        {
            snapshot = null;
            string cleanRoot = SvnRunner.ForceCleanPath(rootPath);
            if (string.IsNullOrWhiteSpace(cleanRoot))
                return false;

            lock (_refreshGate)
            {
                var last = _lastRemoteStatus;
                if (last == null)
                    return false;
                if (!string.Equals(last.Root, cleanRoot, StringComparison.OrdinalIgnoreCase))
                    return false;

                TimeSpan age = DateTime.UtcNow - last.FetchedUtc;
                if (age < TimeSpan.FromSeconds(-5) || age > maxAge)
                    return false;

                snapshot = last;
                return true;
            }
        }

        private RemoteStatusSnapshot StoreRemoteStatusSnapshot(string cleanRoot, string xml, string source)
        {
            var snapshot = new RemoteStatusSnapshot
            {
                Root = cleanRoot,
                Xml = xml,
                FetchedUtc = DateTime.UtcNow,
                Source = source
            };

            lock (_refreshGate)
            {
                _lastRemoteStatus = snapshot;
            }

            return snapshot;
        }

        private List<SVNLockDetails> ParseLocksFromXml(string xmlOutput, string cleanRoot, CancellationToken token)
        {
            var locks = new List<SVNLockDetails>();
            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(xmlOutput);

                XmlNodeList lockNodes = doc.SelectNodes("//repos-status/lock");
                if (lockNodes == null)
                    return locks;

                foreach (XmlNode lockNode in lockNodes)
                {
                    token.ThrowIfCancellationRequested();

                    XmlNode entryNode = lockNode.ParentNode?.ParentNode;
                    if (entryNode == null)
                        continue;

                    string svnPath = entryNode.Attributes?["path"]?.Value ?? "";
                    if (string.IsNullOrWhiteSpace(svnPath))
                        continue;

                    string owner = lockNode.SelectSingleNode("owner")?.InnerText ?? "";
                    if (string.IsNullOrWhiteSpace(owner))
                        continue;

                    string normalizedSvnPath = svnPath.Replace((char)92, '/');
                    string relativePath = NormalizePath(normalizedSvnPath, cleanRoot);

                    locks.Add(new SVNLockDetails
                    {
                        Path = relativePath,
                        FullPath = svnPath,
                        Owner = owner.Trim(),
                        Comment = lockNode.SelectSingleNode("comment")?.InnerText ?? "",
                        CreationDate = lockNode.SelectSingleNode("created")?.InnerText ?? ""
                    });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SVNLogBridge.LogError("SVN XML Parse Error: " + ex.Message);
                return null;
            }

            return locks;
        }

        // =====================================================================
        // TOGGLE SINGLE ITEM
        // =====================================================================

        public async Task ToggleLockSingleItem(SvnTreeElement element, CancellationToken token = default)
        {
            if (element == null)
                return;

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return;

            string rawComment = ReadLockComment();
            string safeComment = SanitizeLockComment(rawComment);

            if (!TryEnterProcessing())
                return;

            bool isLocked = element.LockedByMe;
            string elementName = element.Name;
            string relative = NormalizeProtectionPath(element.FullPath, root);
            string fullPath = MakeAbsolutePath(relative, root);

            LogToLockPanel($"<color=#00E5FF>[Lock]</color> Toggle: {SanitizeForLog(elementName)} (currently {(isLocked ? "locked" : "unlocked")})");

            try
            {
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                if (isLocked)
                {
                    bool unlocked = false;
                    try
                    {
                        await SvnRunner.RunAsync($"unlock {QuoteArg(fullPath)}", root, token: token)
                            .ConfigureAwait(false);
                        unlocked = true;
                    }
                    catch (Exception ex) when (IsNotLockedError(ex) || IsForeignLockError(ex) ||
                                           IsMissingLockTokenError(ex) || IsNodeNotFoundError(ex))
                    {
                        // Zwykły unlock nie przeszedł. Najczęstsza przyczyna:
                        // lock jest Twój na serwerze, ale tokenu nie ma w tej
                        // kopii roboczej. Weryfikujemy właściciela na serwerze
                        // i tylko dla własnego locka robimy unlock --force.
                        var serverLocks = await GetDetailedLocks(root, token).ConfigureAwait(false);
                        if (serverLocks == null)
                        {
                            LogToLockPanel(
                                $"<color=#FFA500>[Lock]</color> Cannot verify server lock for " +
                                $"{SanitizeForLog(elementName)} - unlock aborted. SVN: {SanitizeForLog(ex.Message)}");
                            SVNStatus.ClearLockCache();
                            await RefreshLockCacheAsync(true).ConfigureAwait(false);
                            PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                            return;
                        }

                        string normalizedRelative = NormalizePath(relative, root);
                        var serverLock = serverLocks.FirstOrDefault(l =>
                            l != null &&
                            string.Equals(NormalizePath(l.Path, root), normalizedRelative,
                                StringComparison.OrdinalIgnoreCase));

                        if (serverLock == null)
                        {
                            SVNStatus.ClearLockCache();
                            await RefreshLockCacheAsync(true).ConfigureAwait(false);
                            PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                            LogToLockPanel($"<color=#FFA500>Already unlocked:</color> {SanitizeForLog(elementName)}");
                            return;
                        }

                        string owner = (serverLock.Owner ?? "").Trim();
                        string me = (svnManager?.CurrentUserName ?? "").Trim();
                        bool ownerIsMe = !string.IsNullOrWhiteSpace(me) &&
                            owner.Equals(me, StringComparison.OrdinalIgnoreCase);

                        if (!ownerIsMe)
                        {
                            SVNStatus.ClearLockCache();
                            await RefreshLockCacheAsync(true).ConfigureAwait(false);
                            PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                            LogToLockPanel(
                                $"<color=#8B0000>[Lock]</color> {SanitizeForLog(elementName)} is now locked by " +
                                $"<b>{SanitizeForLog(owner.Length > 0 ? owner : "another user")}</b>. Use Steal.");
                            return;
                        }

                        LogToLockPanel(
                            $"<color=#FFA500>[Lock]</color> Own lock without local token: " +
                            $"{SanitizeForLog(elementName)} - forcing unlock.");
                        unlocked = await TryForceUnlockOwnLockAsync(root, relative, fullPath, token)
                            .ConfigureAwait(false);
                    }

                    if (unlocked)
                    {
                        SVNStatus.ClearLockCache();
                        PostToMainThread(() =>
                        {
                            element.LockedByMe = false;
                            element.LockedByOther = false;
                        });
                        LogToLockPanel($"<color=green>Unlocked:</color> {SanitizeForLog(elementName)}");
                    }
                }
                else
                {
                    string lockCmd = string.IsNullOrEmpty(safeComment)
                        ? $"lock {QuoteArg(fullPath)}"
                        : $"lock -m {QuoteArg(safeComment)} {QuoteArg(fullPath)}";

                    await SvnRunner.RunAsync(lockCmd, root, token: token).ConfigureAwait(false);

                    SVNStatus.ClearLockCache();
                    PostToMainThread(() =>
                    {
                        element.LockedByMe = true;
                        element.LockedByOther = false;
                    });
                    LogToLockPanel($"<color=green>Locked:</color> {SanitizeForLog(elementName)}");
                }

                PostToMainThread(() => ClearLockCommentInput());
                await RefreshLockCacheAsync(true).ConfigureAwait(false);
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel("<color=red>[SVN Lock] Operation cancelled.</color>");
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=red>[SVN Lock Error]: {SanitizeForLog(ex.Message)}</color>");
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // NORMALIZE SERVER / WORKING COPY PATH
        // =====================================================================

        private string NormalizePath(string path)
        {
            return NormalizePath(path, svnManager?.WorkingDir);
        }

        private static string NormalizePath(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "";

            string p = path.Trim().Trim('"', (char)39).Replace((char)92, '/').Trim();
            string r = (root ?? "").Trim().Trim('"', (char)39).Replace((char)92, '/').TrimEnd('/');

            if (string.IsNullOrEmpty(p))
                return "";

            if (!string.IsNullOrEmpty(r))
            {
                if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase))
                    return "";

                if (p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                    return p.Substring(r.Length + 1).TrimStart('/');
            }

            return p.TrimStart('/');
        }

        // =====================================================================
        // CLEANUP
        // =====================================================================

        public async Task CleanupLocks(CancellationToken token = default)
        {
            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return;

            if (!TryEnterProcessing())
                return;

            LogToLockPanel(
                "<b>[Cleanup]</b> Cleaning working copy - finishing interrupted " +
                "operations, releasing internal locks...", append: false);

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                await SvnRunner.RunAsync("cleanup", root, token: token)
                    .ConfigureAwait(false);

                LogToLockPanel("<color=green>[Cleanup]</color> Working copy clean.");

                SVNStatus.ClearLockCache();

                if (svnManager != null)
                {
                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);

                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    svnManager.RaiseRepositoryStateChanged();
                }
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel("<color=#8B0000>[Cleanup] Operation cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=#FFAA00>[Cleanup] Error:</color> {SanitizeForLog(ex.Message)}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        public async Task<LockRefreshResult> RefreshLockCacheAsync(
    bool force = false,
    CancellationToken token = default,
    List<SVNLockDetails> preloadedLocks = null)
        {
            token.ThrowIfCancellationRequested();

            var cache = svnManager?.LockCache;
            if (cache == null)
                return LockRefreshResult.Fail("lock cache unavailable");

            if (preloadedLocks != null)
            {
                return await Task.Run(() => ApplyPreloadedLocks(preloadedLocks), token).ConfigureAwait(false);
            }

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);

            Task<LockRefreshResult> workTask = null;
            RemoteStatusSnapshot snapshotToReuse = null;

            lock (_refreshGate)
            {
                if (!force && cache.IsValid())
                    return LockRefreshResult.Cached(cache.Locks?.Count ?? 0);

                // FIX: swiezy snapshot aplikujemy z XML bez sieci
                // i bez startup deferral. Dotyczy tez force, bo
                // PostProcessStatus wymuszal refresh zaraz po fetchu.
                // Mutacje trzymaja _processingFlag i tu nie wchodza,
                // wiec ich force nadal pobiera swieze dane.
                if (Volatile.Read(ref _processingFlag) == 0 &&
                    TryGetFreshRemoteStatus(
                        root,
                        TimeSpan.FromSeconds(RemoteStatusReuseSeconds),
                        out var freshSnapshot))
                {
                    snapshotToReuse = freshSnapshot;
                }
                else if (_activeRefreshTask != null && !_activeRefreshTask.IsCompleted)
                {
                    workTask = _activeRefreshTask;
                }
                else
                {
                    workTask = Task.Run(() => DoRefreshAsync(token), token);
                    _activeRefreshTask = workTask;
                }
            }

            if (snapshotToReuse != null)
            {
                return await Task.Run(() =>
                {
                    var locks = ParseLocksFromXml(snapshotToReuse.Xml, root, token);
                    if (locks == null)
                        return LockRefreshResult.Fail("lock data unavailable");

                    double ageMs = (DateTime.UtcNow - snapshotToReuse.FetchedUtc).TotalMilliseconds;
                    SVNLogBridge.LogWarning(
                        $"[PERF] Lock refresh reusing remote status snapshot " +
                        $"age={ageMs:F0} ms, locks={locks.Count}");

                    return ApplyPreloadedLocks(locks);
                }, token).ConfigureAwait(false);
            }

            return await workTask.ConfigureAwait(false);
        }

        private LockRefreshResult ApplyPreloadedLocks(List<SVNLockDetails> locks)
        {
            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return LockRefreshResult.Fail("no working directory");

            var newLocks = new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in locks)
            {
                if (l == null) continue;
                string normalized = NormalizePath(l.FullPath, root);
                if (string.IsNullOrWhiteSpace(normalized)) continue;
                newLocks[normalized] = l;
            }

            svnManager?.LockCache?.ReplaceAll(newLocks);
            PostToMainThread(() => ApplyLocksToTree());
            return LockRefreshResult.Ok(newLocks.Count);
        }

        private async Task<LockRefreshResult> DoRefreshAsync(CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();

                // Startup: let interactive server operations (e.g. BranchTag
                // lists when the user opens the panel) go first. The lock
                // fetch is a 5+ second status -u and blocks the runner queue.
                double elapsedSeconds = (DateTime.UtcNow - _createdUtc).TotalSeconds;
                if (elapsedSeconds < StartupLockDelaySeconds)
                {
                    int delayMs = (int)((StartupLockDelaySeconds - elapsedSeconds) * 1000);
                    SVNLogBridge.LogWarning(
                        $"[PERF] Lock fetch deferred {delayMs} ms (startup)");
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                }

                string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                    return LockRefreshResult.Fail("no working directory");

                var locks = await GetDetailedLocks(root, token).ConfigureAwait(false);

                if (locks == null)
                {
                    SVNLogBridge.LogToOutput(
                        "<color=yellow>[SVNLock] Lock refresh: server data unavailable - cache preserved.</color>");
                    return LockRefreshResult.Fail("lock data unavailable");
                }

                return ApplyPreloadedLocks(locks);
            }
            catch (OperationCanceledException)
            {
                SVNLogBridge.LogLine("<color=#8B0000>[Lock] Cache refresh cancelled.</color>");
                return LockRefreshResult.Fail("cancelled");
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"Lock cache refresh failed: {ex.Message}");
                return LockRefreshResult.Fail(ex.Message);
            }
        }

        // =====================================================================
        // APPLY LOCKS TO TREE
        // =====================================================================

        private void ApplyLocksToTree(bool refreshUI = true)
        {
            var status = svnManager?.GetModule<SVNStatus>();
            if (status == null)
                return;

            var data = status.GetCurrentData();
            if (data == null)
                return;

            var locksDict = svnManager?.LockCache?.Locks;
            if (locksDict == null)
                return;

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            string currentUser = (svnManager?.CurrentUserName ?? "").Trim();

            foreach (var e in data)
            {
                if (e == null)
                    continue;

                e.LockedByMe = false;
                e.LockedByOther = false;

                string normalized = NormalizePath(e.FullPath, root);
                if (string.IsNullOrWhiteSpace(normalized))
                    continue;

                if (locksDict.TryGetValue(normalized, out var lockInfo))
                {
                    bool isMine = !string.IsNullOrWhiteSpace(currentUser) &&
                                  (lockInfo.Owner ?? "").Trim().Equals(currentUser, StringComparison.OrdinalIgnoreCase);
                    e.LockedByMe = isMine;
                    e.LockedByOther = !isMine;
                }
            }

            if (refreshUI)
                status.RefreshVisibleUIOnly();
        }

        // =====================================================================
        // LOCK COMMENT
        // =====================================================================

        private string ReadLockComment() => svnUI?.LockCommentInput?.text ?? "";

        private void ClearLockCommentInput()
        {
            if (svnUI?.LockCommentInput != null)
                svnUI.LockCommentInput.text = "";
        }

        private static string SanitizeLockComment(string comment)
        {
            if (string.IsNullOrEmpty(comment))
                return "";

            const string allowed = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 .,:;!?'()-_";
            var sb = new StringBuilder(comment.Length);

            foreach (char c in comment)
                if (allowed.IndexOf(c) >= 0)
                    sb.Append(c);

            string sanitized = sb.ToString().Trim();
            return sanitized.Length > 200 ? sanitized.Substring(0, 200) : sanitized;
        }

        // =====================================================================
        // LOCK ALL PROTECTED
        // =====================================================================

        public async Task LockAllProtectedAsync(string scopeFolder = null, CancellationToken token = default)
        {
            LogToLockPanel($"[SVNLock] LockAllProtectedAsync, scope='{SanitizeForLog(scopeFolder)}'");

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return;

            if (string.IsNullOrWhiteSpace(scopeFolder))
            {
                LogToLockPanel(
                    "<color=#FFAA00>[Lock] No scope given - " +
                    "enter a folder path or '.' for the whole working copy. " +
                    "Nothing locked.</color>");
                return;
            }

            string scopeRel = NormalizeScopeFolder(scopeFolder, root, out string scopeError);
            if (scopeError != null)
            {
                LogToLockPanel($"<color=#991B1B>[Lock] {SanitizeForLog(scopeError)}</color>");
                return;
            }

            string scopeLabel = string.IsNullOrEmpty(scopeRel)
                ? "(whole working copy)"
                : $"(scope: {SanitizeForLog(scopeRel)})";

            if (!string.IsNullOrEmpty(scopeRel))
            {
                string scopeAbs = MakeAbsolutePath(scopeRel, root);
                if (!Directory.Exists(scopeAbs) && !File.Exists(scopeAbs))
                {
                    LogToLockPanel(
                        "<color=#FFAA00>[Lock] Path does not exist: " +
                        $"{SanitizeForLog(scopeRel)} - check the path. Nothing locked.</color>");
                    return;
                }
            }

            if (!TryEnterProcessing())
                return;

            try
            {
                token.ThrowIfCancellationRequested();

                LogToLockPanel(
                    $"<b><color=#1E90FF>[Lock]</color></b> " +
                    $"Locking protected files without a lock {scopeLabel}...",
                    append: false);

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                var protection = svnManager?.GetModule<SVNFileProtection>();
                if (protection == null)
                {
                    LogToLockPanel("<color=#FFAA00>[Lock] SVNFileProtection module unavailable.</color>");
                    return;
                }

                // Bez timeoutu i bez Task.WhenAny: snapshot nie zostaje
                // jako sierota w tle po zwolnieniu IsProcessing.
                List<SVNFileProtection.ProtectionInfo> snapshot =
                    await protection.GetProtectionSnapshotAsync(token).ConfigureAwait(false);

                if (snapshot == null)
                {
                    LogToLockPanel("<color=#991B1B>[Lock] Protection snapshot is NULL.</color>");
                    return;
                }

                int skippedState = 0, skippedLocked = 0, skippedScope = 0,
                    skippedPath = 0, skippedMissing = 0;

                var normalizedCandidates = new List<ProtectedLockCandidate>();

                foreach (var info in snapshot)
                {
                    if (info == null) { skippedPath++; continue; }

                    if (info.State != SVNFileProtection.ProtectionState.Protected)
                    { skippedState++; continue; }

                    string normalizedPath = NormalizeProtectionPath(info.Path, root);
                    if (string.IsNullOrWhiteSpace(normalizedPath))
                    { skippedPath++; continue; }

                    if (!IsPathInScope(normalizedPath, scopeRel))
                    { skippedScope++; continue; }

                    if (!string.IsNullOrWhiteSpace(info.LockOwner))
                    { skippedLocked++; continue; }

                    string absolutePath = MakeAbsolutePath(normalizedPath, root);
                    if (!File.Exists(absolutePath))
                    {
                        skippedMissing++;
                        LogToLockPanel(
                            $"<color=#FFAA00>[Lock] Protected file does not exist locally: " +
                            $"{SanitizeForLog(normalizedPath)}</color>");
                        continue;
                    }

                    normalizedCandidates.Add(new ProtectedLockCandidate
                    {
                        Info = info,
                        RelativePath = normalizedPath,
                        AbsolutePath = absolutePath
                    });
                }

                var candidates = normalizedCandidates
                    .GroupBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                int duplicates = normalizedCandidates.Count - candidates.Count;

                LogToLockPanel(
                    $"<color=#00E5FF>[Lock]</color> Filter: {snapshot.Count} → {candidates.Count} " +
                    $"(state:{skippedState}, alreadyLocked:{skippedLocked}, outOfScope:{skippedScope}, " +
                    $"invalidPath:{skippedPath}, missingOnDisk:{skippedMissing}, duplicates:{duplicates})");

                if (candidates.Count == 0)
                {
                    LogToLockPanel($"<color=yellow>[Lock] No protected files without a lock {scopeLabel}.</color>");

                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                    return;
                }

                var toLock = candidates.Select(x => x.AbsolutePath).ToList();

                LogToLockPanel($"<color=#00E5FF>[Lock]</color> Locking {toLock.Count} protected file(s) {scopeLabel}...");

                int commandSuccess = 0;

                string targetsFile = Path.Combine(
                    Path.GetTempPath(),
                    $"svn_lock_{Guid.NewGuid():N}.txt");

                try
                {
                    await File.WriteAllLinesAsync(targetsFile, toLock, new UTF8Encoding(false), token).ConfigureAwait(false);

                    try
                    {
                        await SvnRunner.RunAsync($"lock --targets {QuoteArg(targetsFile)}", root, token: token)
                            .ConfigureAwait(false);

                        commandSuccess = toLock.Count;
                        LogToLockPanel("<color=#00FF00>[Lock] Batch svn lock completed.</color>");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception batchEx)
                    {
                        LogToLockPanel("<color=#FFAA00>[Lock] Batch lock failed - retrying per file.</color>");
                        LogToLockPanel($"<color={SVNColors.Dim}>SVN: {SanitizeForLog(batchEx.Message)}</color>");

                        foreach (string file in toLock)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                await SvnRunner.RunAsync($"lock {QuoteArg(file)}", root, token: token)
                                    .ConfigureAwait(false);

                                commandSuccess++;
                                LogToLockPanel($"<color=#00FF00>[Lock] OK:</color> {SanitizeForLog(Path.GetFileName(file))}");
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex)
                            {
                                LogToLockPanel($"<color=#FFAA00>[Lock] FAILED:</color> {SanitizeForLog(Path.GetFileName(file))} - {SanitizeForLog(ex.Message)}");
                            }
                        }
                    }
                }
                finally
                {
                    TryDeleteFile(targetsFile);
                }

                LogToLockPanel("<color=#00E5FF>[Lock]</color> Verifying locks on SVN server...");

                List<SVNLockDetails> verifiedLocks = null;
                try
                {
                    verifiedLocks = await GetDetailedLocks(root, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception verifyEx)
                {
                    LogToLockPanel($"<color=#FFAA00>[Lock] Verification failed: {SanitizeForLog(verifyEx.Message)}</color>");
                }

                if (verifiedLocks == null)
                {
                    LogToLockPanel(
                        $"<color=yellow>[Lock] Locks sent: {commandSuccess}/{candidates.Count} " +
                        $"protected file(s) {scopeLabel} - server verification unavailable. " +
                        "Use 'Show Locks' to confirm.</color>");
                }
                else
                {
                    var verifiedSet = new HashSet<string>(
                        verifiedLocks
                            .Where(x => x != null && !string.IsNullOrWhiteSpace(x.FullPath))
                            .Select(x => NormalizePath(x.FullPath, root)),
                        StringComparer.OrdinalIgnoreCase);

                    int actuallyLocked = candidates.Count(x => verifiedSet.Contains(x.RelativePath));

                    LogToLockPanel(
                        $"<color=green>[Lock] Locked {actuallyLocked}/{candidates.Count} " +
                        $"protected file(s) {scopeLabel}.</color>");

                    if (commandSuccess != actuallyLocked)
                    {
                        LogToLockPanel(
                            $"<color=#FFAA00>[Lock] Command OK count: {commandSuccess}, " +
                            $"server-confirmed: {actuallyLocked}.</color>");
                    }
                }

                if (svnManager != null)
                {
                    if (commandSuccess > 0)
                        svnManager.DiskChangesDetected = true;

                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token, preloadedLocks: verifiedLocks)
                        .ConfigureAwait(false);

                    PostToMainThread(() => svnManager.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                    svnManager.RaiseRepositoryStateChanged();
                }
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel("<color=#991B1B>[Lock] Operation cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=#991B1B>[Lock protected error]</color> {SanitizeForLog(ex.Message)}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // SCOPE NORMALIZATION
        // =====================================================================

        private static string NormalizeScopeFolder(string input, string root, out string scopeError)
        {
            scopeError = null;

            string s = (input ?? "").Trim().Trim('"', (char)39).Replace((char)92, '/').Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(s))
            {
                scopeError = "No scope given - enter a folder path or '.' for the whole working copy.";
                return "";
            }

            if (s == ".")
                return "";

            string r = (root ?? "").Trim().Trim('"', (char)39).Replace((char)92, '/').TrimEnd('/');

            if (!string.IsNullOrEmpty(r))
            {
                if (string.Equals(s, r, StringComparison.OrdinalIgnoreCase))
                    return "";

                if (s.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                    s = s.Substring(r.Length + 1);
                else if (Path.IsPathRooted(s) || s.IndexOf(':') >= 0 || s.StartsWith("//", StringComparison.Ordinal))
                {
                    scopeError = $"Scope folder is OUTSIDE the working copy: {s} - nothing locked.";
                    return "";
                }
            }

            return s.TrimStart('/');
        }

        // =====================================================================
        // PROTECTION PATH NORMALIZATION
        // =====================================================================

        private static string NormalizeProtectionPath(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "";

            string p = path.Trim().Trim('"', (char)39).Replace((char)92, '/').Trim();
            string r = (root ?? "").Trim().Trim('"', (char)39).Replace((char)92, '/').TrimEnd('/');

            if (string.IsNullOrWhiteSpace(p))
                return "";

            if (!string.IsNullOrWhiteSpace(r))
            {
                if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase))
                    return "";

                if (p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                    return p.Substring(r.Length + 1).TrimStart('/');

                if (Path.IsPathRooted(p) || p.IndexOf(':') >= 0 || p.StartsWith("//", StringComparison.Ordinal))
                    return "";
            }

            return p.TrimStart('/');
        }

        // =====================================================================
        // SCOPE TEST
        // =====================================================================

        private static bool IsPathInScope(string path, string scopeRel)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string p = path.Replace((char)92, '/').Trim().TrimStart('/').TrimEnd('/');
            string s = (scopeRel ?? "").Replace((char)92, '/').Trim().Trim('/');

            if (string.IsNullOrEmpty(s))
                return true;

            if (string.Equals(p, s, StringComparison.OrdinalIgnoreCase))
                return true;

            return p.StartsWith(s + "/", StringComparison.OrdinalIgnoreCase);
        }

        // =====================================================================
        // ABSOLUTE PATH
        // =====================================================================

        private static string MakeAbsolutePath(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path))
                return "";

            string cleanPath = path.Trim().Trim('"', (char)39).Replace((char)92, '/');
            string cleanRoot = (root ?? "").Trim().Trim('"', (char)39).Replace((char)92, '/').TrimEnd('/');

            if (string.IsNullOrWhiteSpace(cleanRoot))
                return cleanPath;

            if (Path.IsPathRooted(cleanPath) || cleanPath.IndexOf(':') >= 0 || cleanPath.StartsWith("//", StringComparison.Ordinal))
                return SvnRunner.ForceCleanPath(cleanPath);

            return SvnRunner.ForceCleanPath(cleanRoot + "/" + cleanPath.TrimStart('/'));
        }

        // =====================================================================
        // SINGLE FILE LOCK
        // =====================================================================

        public async Task<bool> LockSingleFileAsync(string fullPath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return false;

            string rawComment = ReadLockComment();
            string safeComment = SanitizeLockComment(rawComment);

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            if (!TryEnterProcessing())
                return false;

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string absolutePath = MakeAbsolutePath(fullPath, root);

                string cmd = string.IsNullOrEmpty(safeComment)
                    ? $"lock {QuoteArg(absolutePath)}"
                    : $"lock -m {QuoteArg(safeComment)} {QuoteArg(absolutePath)}";

                LogToLockPanel($"<color=#00E5FF>[Lock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");

                await SvnRunner.RunAsync(cmd, root, token: token).ConfigureAwait(false);

                SVNStatus.ClearLockCache();
                PostToMainThread(() => ClearLockCommentInput());
                await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                LogToLockPanel($"<color=green>Locked:</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel($"<color=red>[Lock Cancelled]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}");
                return false;
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=red>[Lock Error]:</color> {SanitizeForLog(Path.GetFileName(fullPath))} - {SanitizeForLog(ex.Message)}");
                return false;
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // SINGLE FILE UNLOCK
        // =====================================================================

        public async Task<bool> UnlockSingleFileAsync(string fullPath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return false;

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            if (!TryEnterProcessing())
                return false;

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string absolutePath = MakeAbsolutePath(fullPath, root);
                string relativePath = NormalizeProtectionPath(absolutePath, root);
                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    LogToLockPanel(
                        $"<color=#991B1B>[Unlock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))} " +
                        "is outside the working copy, aborted.");
                    return false;
                }

                LogToLockPanel($"<color=#00E5FF>[Unlock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");

                try
                {
                    string output = await SvnRunner.RunAsync(
                            $"unlock {QuoteArg(absolutePath)}", root, token: token)
                        .ConfigureAwait(false);

                    if (ContainsUnlockWarning(output))
                        throw new InvalidOperationException(output);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (IsNotLockedError(ex) ||
                                           IsMissingLockTokenError(ex) ||
                                           IsNodeNotFoundError(ex) ||
                                           IsForeignLockError(ex))
                {
                    var serverLocks = await GetDetailedLocks(root, token).ConfigureAwait(false);
                    if (serverLocks == null)
                    {
                        LogToLockPanel(
                            $"<color=#FFA500>[Unlock]</color> Cannot verify server lock for " +
                            $"{SanitizeForLog(Path.GetFileName(absolutePath))}, aborted. SVN: {SanitizeForLog(ex.Message)}");
                        return false;
                    }

                    var serverLock = serverLocks.FirstOrDefault(l =>
                        l != null &&
                        string.Equals(
                            NormalizePath(!string.IsNullOrWhiteSpace(l.Path) ? l.Path : l.FullPath, root),
                            relativePath,
                            StringComparison.OrdinalIgnoreCase));

                    if (serverLock == null)
                    {
                        SVNStatus.ClearLockCache();
                        await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                        PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                        LogToLockPanel(
                            $"<color=#FFA500>[Unlock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))} " +
                            "was not locked (cache was stale).");
                        return true;
                    }

                    string owner = (serverLock.Owner ?? "").Trim();
                    string me = (svnManager?.CurrentUserName ?? "").Trim();
                    bool ownerIsMe = !string.IsNullOrWhiteSpace(me) &&
                        owner.Equals(me, StringComparison.OrdinalIgnoreCase);

                    if (!ownerIsMe)
                    {
                        SVNStatus.ClearLockCache();
                        await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                        PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                        LogToLockPanel(
                            $"<color=#8B0000>[Unlock] Refused:</color> {SanitizeForLog(Path.GetFileName(absolutePath))} " +
                            $"is now locked by <b>{SanitizeForLog(owner.Length > 0 ? owner : "another user")}</b>. Use Steal.");
                        return false;
                    }

                    bool forced = await TryForceUnlockOwnLockAsync(
                            root, relativePath, absolutePath, token)
                        .ConfigureAwait(false);

                    if (!forced)
                    {
                        LogToLockPanel(
                            $"<color=#991B1B>[Unlock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))} " +
                            "could not build repository URL, lock left on server.");
                        return false;
                    }
                }

                SVNStatus.ClearLockCache();
                await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                LogToLockPanel($"<color=green>Unlocked:</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel($"<color=red>[Unlock Cancelled]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}");
                return false;
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=red>[Unlock Error]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}: {SanitizeForLog(ex.Message)}");
                return false;
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // STEAL LOCK
        // =====================================================================

        public async Task<bool> StealLockAsync(string fullPath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return false;

            string rawComment = ReadLockComment();
            string safeComment = SanitizeLockComment(rawComment);

            string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return false;

            if (!TryEnterProcessing())
                return false;

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string absolutePath = MakeAbsolutePath(fullPath, root);

                LogToLockPanel($"<color=#8B0000>[Steal]</color> {SanitizeForLog(Path.GetFileName(absolutePath))} - taking over the lock...");

                {
                    try
                    {
                        await SvnRunner.RunAsync($"unlock --force {QuoteArg(absolutePath)}", root, token: token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsNotLockedError(ex))
                    {
                    }
                    catch (Exception ex)
                    {
                        SVNStatus.ClearLockCache();
                        LogToLockPanel(
                            $"<color=#991B1B>[Steal] Unlock failed:</color> {SanitizeForLog(Path.GetFileName(absolutePath))} - {SanitizeForLog(ex.Message)}");
                        return false;
                    }
                }

                string lockCmd = string.IsNullOrEmpty(safeComment)
                    ? $"lock {QuoteArg(absolutePath)}"
                    : $"lock -m {QuoteArg(safeComment)} {QuoteArg(absolutePath)}";

                {
                    try
                    {
                        await SvnRunner.RunAsync(lockCmd, root, token: token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        SVNStatus.ClearLockCache();
                        try { await RefreshLockCacheAsync(true, token).ConfigureAwait(false); } catch { }
                        PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                        LogToLockPanel(
                            $"<color=#991B1B>[Steal] UNLOCK succeeded but LOCK failed:</color> {SanitizeForLog(Path.GetFileName(absolutePath))} - {SanitizeForLog(ex.Message)}\n" +
                            "<color=#FFAA00>File is now UNPROTECTED. Retry the steal, or lock manually.</color>");
                        return false;
                    }
                }

                SVNStatus.ClearLockCache();
                PostToMainThread(() => ClearLockCommentInput());
                await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                LogToLockPanel($"<color=green>Lock stolen and taken:</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");
                return true;
            }
            catch (OperationCanceledException)
            {
                SVNStatus.ClearLockCache();
                LogToLockPanel($"<color=red>[Steal Cancelled]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}");
                return false;
            }
            catch (Exception ex)
            {
                SVNStatus.ClearLockCache();
                LogToLockPanel($"<color=red>[Steal Error]:</color> {SanitizeForLog(Path.GetFileName(fullPath))} - {SanitizeForLog(ex.Message)}");
                return false;
            }
            finally
            {
                ExitProcessing();
            }
        }

        // =====================================================================
        // FORCE UNLOCK OWN LOCK (NO LOCAL NODE / NO TOKEN)
        // Caller MUSI zweryfikować na serwerze, że owner == current user.
        // =====================================================================

        private async Task<bool> TryForceUnlockOwnLockAsync(
            string root, string relativePath, string absolutePath, CancellationToken token)
        {
            try
            {
                string output = await SvnRunner.RunAsync(
                        $"unlock --force {QuoteArg(absolutePath)}", root, token: token)
                    .ConfigureAwait(false);

                if (!ContainsUnlockWarning(output))
                    return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (IsNodeNotFoundError(ex) ||
                                       IsMissingLockTokenError(ex) ||
                                       IsNotLockedError(ex))
            {
            }

            string baseUrl = await TryGetWorkingCopyRepositoryBaseUrlAsync(root, token)
                .ConfigureAwait(false);
            string fileUrl = BuildRepositoryFileUrl(baseUrl, relativePath);
            if (string.IsNullOrWhiteSpace(fileUrl))
                return false;

            string urlOutput = await SvnRunner.RunAsync(
                    $"unlock --force {QuoteArg(fileUrl)}", root, token: token)
                .ConfigureAwait(false);

            return (urlOutput ?? "").IndexOf("W160042", StringComparison.OrdinalIgnoreCase) < 0;
        }

        private async Task<string> TryGetWorkingCopyRepositoryBaseUrlAsync(
            string root, CancellationToken token)
        {
            try
            {
                string xml = await SvnRunner.RunAsync(
                        $"info --xml {QuoteArg(root)}", root, token: token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(xml))
                    return null;

                int start = xml.IndexOf('<');
                if (start > 0)
                    xml = xml.Substring(start);

                var doc = new XmlDocument();
                doc.LoadXml(xml);

                string reposRoot = doc.SelectSingleNode("//repository/root")?.InnerText?.Trim();
                string relativeUrl = doc.SelectSingleNode("//relative-url")?.InnerText?.Trim();

                if (!string.IsNullOrWhiteSpace(reposRoot))
                {
                    reposRoot = reposRoot.TrimEnd('/');
                    if (string.IsNullOrWhiteSpace(relativeUrl) || relativeUrl == "^")
                        return reposRoot;
                    if (relativeUrl.StartsWith("^/", StringComparison.Ordinal))
                    {
                        string rel = relativeUrl.Substring(2).Trim('/');
                        return rel.Length == 0 ? reposRoot : BuildRepositoryFileUrl(reposRoot, rel);
                    }
                    return reposRoot;
                }

                string url = doc.SelectSingleNode("//entry/url")?.InnerText?.Trim();
                return string.IsNullOrWhiteSpace(url) ? null : url.TrimEnd('/');
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return null;
            }
        }

        private static string BuildRepositoryFileUrl(string baseUrl, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(relativePath))
                return null;

            string rel = relativePath.Replace((char)92, '/').Trim('/');
            if (rel.Length == 0)
                return null;

            var segments = rel
                .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => Uri.EscapeDataString(Uri.UnescapeDataString(s)));

            return baseUrl.TrimEnd('/') + "/" + string.Join("/", segments);
        }

        private static bool ContainsUnlockWarning(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;

            return output.IndexOf("W160039", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("W160042", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("is not locked", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("nie jest zablokowan", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // =====================================================================
        // ERROR CLASSIFIERS
        // =====================================================================

        private static bool IsAlreadyLockedError(Exception ex)
        {
            if (ex == null) return false;
            string m = ex.Message ?? "";
            return m.IndexOf("W160035", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("E160035", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("E160037", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("already locked", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsNotLockedError(Exception ex)
        {
            if (ex == null) return false;
            string m = ex.Message ?? "";
            return m.IndexOf("is not locked", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("nie jest zablokowan", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("W160039", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("E160039", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsMissingLockTokenError(Exception ex)
        {
            if (ex == null) return false;
            string m = ex.Message ?? "";
            return m.IndexOf("W160042", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("E160042", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("lock token", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsNodeNotFoundError(Exception ex)
        {
            if (ex == null) return false;
            string m = ex.Message ?? "";
            return m.IndexOf("E155010", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("W155010", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("was not found", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsForeignLockError(Exception ex)
        {
            if (ex == null) return false;
            string m = ex.Message ?? "";
            return m.IndexOf("locked by", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("E160037", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("not owned by you", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractLockOwnerFromError(string errorMsg)
        {
            if (string.IsNullOrEmpty(errorMsg)) return null;

            string[] markers =
            {
                "locked by user '",
                "locked by '",
                "zablokowany przez użytkownika '",
                "zablokowany przez '"
            };

            foreach (string marker in markers)
            {
                int idx = errorMsg.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) continue;

                int start = idx + marker.Length;
                int end = errorMsg.IndexOf((char)39, start);
                if (end > start)
                    return errorMsg.Substring(start, end - start).Trim();
            }

            return null;
        }

        public sealed class RemoteStatusSnapshot
        {
            public string Root;
            public string Xml;
            public DateTime FetchedUtc;
            public string Source;
        }

        private RemoteStatusSnapshot _lastRemoteStatus;

        // =====================================================================
        // HELPERS
        // =====================================================================

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        // =====================================================================
        // INTERNAL CANDIDATE
        // =====================================================================

        private sealed class ProtectedLockCandidate
        {
            public SVNFileProtection.ProtectionInfo Info;
            public string RelativePath;
            public string AbsolutePath;
        }
    }
}