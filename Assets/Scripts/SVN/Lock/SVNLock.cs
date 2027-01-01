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
    /// === FIX P1: RefreshLockCacheAsync — shared in-flight Task. Poprzednio
    /// _isRefreshingLocksFlag + early-return → concurrent caller myślał że cache
    /// jest świeży, a był stary. Teraz: await tego samego Taska, wynik
    /// (Succeeded / FromCache / Error) zwracany przez LockRefreshResult.
    ///
    /// === FIX P1: GetDetailedLocks zwraca null przy błędzie (XML parse / network)
    /// zamiast pustej listy. RefreshLockCacheAsync przy null NIE wywołuje
    /// ReplaceAll → nie czyści cache przy awarii. Callery sprawdzają null.
    ///
    /// === FIX P2: ReadLockComment() przeniesione PRZED pierwszy await
    /// (LockSingleFileAsync, StealLockAsync, ToggleLockSingleItem) — TMP_InputField.text
    /// czyta tylko z main thread.
    ///
    /// === FIX P2: IsAlreadyLockedError — usunięte E200009 (illegal target,
    /// nie "already locked"); dodane W160035, E160035, E160037.
    /// </summary>
    public class SVNLock : SVNBase
    {
        private const int CommandTimeoutSeconds = 30;

        private readonly int _mainThreadId;
        private int _processingFlag;

        // === P1 FIX: shared refresh task.
        private Task<LockRefreshResult> _activeRefreshTask;
        private readonly object _refreshGate = new();

        public SVNLock(SVNUI svnUI, SVNManager svnManager)
            : base(svnUI, svnManager)
        {
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        // =====================================================================
        // LockRefreshResult — wynik RefreshLockCacheAsync.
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
            => await LockModified();

        public async void ShowAllLocksButton()
            => await ShowAllLocks();

        public async void UnlockAllButton()
            => await UnlockAll();

        public async void CleanupLocksButton()
            => await CleanupLocks();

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
                    LogToLockPanel("<color=#FFAA00>[Lock] svn status -u failed — cannot verify existing locks. Attempting lock anyway; already-locked files will be reported by SVN.</color>");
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

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                    await SvnRunner.RunAsync($"lock --targets {QuoteArg(targetsFile)}", root, token: cts.Token)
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
                LogToLockPanel("<color=#8B0000>[Lock] Operation cancelled or timed out.</color>");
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
                    LogToLockPanel("<color=#991B1B>[Unlock] svn status -u failed — cannot identify your locks. Aborted.</color>");
                    return;
                }

                string currentUser = (svnManager?.CurrentUserName ?? "").Trim();

                var myLocksPaths = allLocks
                    .Where(l => l != null &&
                                !string.IsNullOrWhiteSpace(l.Owner) &&
                                !string.IsNullOrWhiteSpace(currentUser) &&
                                l.Owner.Trim().Equals(currentUser, StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.FullPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (myLocksPaths.Count == 0)
                {
                    LogToLockPanel("You do not own any locked files.");
                    return;
                }

                int successCount = 0;
                int foreignCount = 0;
                int failedCount = 0;

                string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_unlock_{Guid.NewGuid():N}.txt");
                try
                {
                    await File.WriteAllLinesAsync(targetsFile, myLocksPaths, new UTF8Encoding(false), token)
                        .ConfigureAwait(false);

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                    try
                    {
                        await SvnRunner.RunAsync($"unlock --targets {QuoteArg(targetsFile)}", root, token: cts.Token)
                            .ConfigureAwait(false);
                        successCount = myLocksPaths.Count;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception batchEx)
                    {
                        LogToLockPanel("<color=#FFAA00>[Unlock] Batch failed, retrying per-file.</color>");
                        LogToLockPanel($"<color={SVNColors.Dim}>SVN: {SanitizeForLog(batchEx.Message)}</color>");

                        foreach (var path in myLocksPaths)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                using var fileCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                                fileCts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                                await SvnRunner.RunAsync($"unlock {QuoteArg(path)}", root, token: fileCts.Token)
                                    .ConfigureAwait(false);
                                successCount++;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) when (IsForeignLockError(ex))
                            {
                                string owner = ExtractLockOwnerFromError(ex.Message);
                                LogToLockPanel(
                                    $"<color=#8B0000>[Unlock]</color> {SanitizeForLog(Path.GetFileName(path))} " +
                                    $"now locked by {SanitizeForLog(owner ?? "another user")} — skipped.");
                                foreignCount++;
                            }
                            catch (Exception ex) when (IsNotLockedError(ex))
                            {
                                successCount++;
                            }
                            catch (Exception ex)
                            {
                                LogToLockPanel($"<color=#991B1B>[Unlock]</color> {SanitizeForLog(Path.GetFileName(path))} — {SanitizeForLog(ex.Message)}");
                                failedCount++;
                            }
                        }
                    }
                }
                finally
                {
                    TryDeleteFile(targetsFile);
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
                LogToLockPanel("<color=#8B0000>[Unlock] Operation cancelled or timed out.</color>");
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
                LogToLockPanel("<color=#991B1B>[Locks] svn status -u failed — cannot fetch server locks.</color>");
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

            string xmlOutput;
            try
            {
                xmlOutput = await SvnRunner.RunAsync("status --xml -u", cleanRoot, token: token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SVNLogBridge.LogError("SVN lock fetch failed: " + ex.Message);
                return null;
            }

            if (string.IsNullOrWhiteSpace(xmlOutput))
                return new List<SVNLockDetails>();

            var locks = new List<SVNLockDetails>();
            try
            {
                var doc = new XmlDocument();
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

        public async Task ToggleLockSingleItem(SvnTreeElement element)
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

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(CommandTimeoutSeconds));

                if (isLocked)
                {
                    bool unlocked = false;
                    try
                    {
                        await SvnRunner.RunAsync($"unlock {QuoteArg(fullPath)}", root, token: cts.Token)
                            .ConfigureAwait(false);
                        unlocked = true;
                    }
                    catch (Exception ex) when (IsNotLockedError(ex) || IsForeignLockError(ex))
                    {
                        // Zwykły unlock nie przeszedł. Najczęstsza przyczyna:
                        // lock jest Twój na serwerze, ale tokenu nie ma w tej
                        // kopii roboczej. Weryfikujemy właściciela na serwerze
                        // i tylko dla własnego locka robimy unlock --force.
                        var serverLocks = await GetDetailedLocks(root, cts.Token).ConfigureAwait(false);
                        if (serverLocks == null)
                        {
                            LogToLockPanel(
                                $"<color=#FFA500>[Lock]</color> Cannot verify server lock for " +
                                $"{SanitizeForLog(elementName)} — unlock aborted. SVN: {SanitizeForLog(ex.Message)}");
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
                            $"{SanitizeForLog(elementName)} — forcing unlock.");
                        await SvnRunner.RunAsync($"unlock --force {QuoteArg(fullPath)}", root, token: cts.Token)
                            .ConfigureAwait(false);
                        unlocked = true;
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

                    await SvnRunner.RunAsync(lockCmd, root, token: cts.Token).ConfigureAwait(false);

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
                LogToLockPanel("<color=red>[SVN Lock] Operation timed out or cancelled.</color>");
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
                "<b>[Cleanup]</b> Cleaning working copy — finishing interrupted " +
                "operations, releasing internal locks...", append: false);

            try
            {
                token.ThrowIfCancellationRequested();

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));

                await SvnRunner.RunAsync("cleanup", root, token: cts.Token)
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
                LogToLockPanel("<color=#8B0000>[Cleanup] Operation cancelled or timed out.</color>");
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

            Task<LockRefreshResult> workTask;

            lock (_refreshGate)
            {
                if (!force && cache.IsValid())
                    return LockRefreshResult.Cached(cache.Locks?.Count ?? 0);

                if (_activeRefreshTask != null && !_activeRefreshTask.IsCompleted)
                {
                    workTask = _activeRefreshTask;
                }
                else
                {
                    workTask = Task.Run(() => DoRefreshAsync(token), token);
                    _activeRefreshTask = workTask;
                }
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

        // Block 6: SVNLock.cs -> DoRefreshAsync
        private async Task<LockRefreshResult> DoRefreshAsync(CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();

                string root = SvnRunner.ForceCleanPath(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                    return LockRefreshResult.Fail("no working directory");

                var locks = await GetDetailedLocks(root, token).ConfigureAwait(false);

                if (locks == null)
                {
                    SVNLogBridge.LogToOutput(
                        "<color=yellow>[SVNLock] Lock refresh: server data unavailable — cache preserved.</color>");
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
                    "<color=#FFAA00>[Lock] No scope given — " +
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
                        $"{SanitizeForLog(scopeRel)} — check the path. Nothing locked.</color>");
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

                List<SVNFileProtection.ProtectionInfo> snapshot;
                try
                {
                    snapshot = await RunWithTimeoutAsync(
                        () => protection.GetProtectionSnapshotAsync(token),
                        TimeSpan.FromSeconds(CommandTimeoutSeconds)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    LogToLockPanel("<color=#991B1B>[Lock] Protection snapshot timed out after 30s.</color>");
                    return;
                }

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
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        cts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                        await SvnRunner.RunAsync($"lock --targets {QuoteArg(targetsFile)}", root, token: cts.Token)
                            .ConfigureAwait(false);

                        commandSuccess = toLock.Count;
                        LogToLockPanel("<color=#00FF00>[Lock] Batch svn lock completed.</color>");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception batchEx)
                    {
                        LogToLockPanel("<color=#FFAA00>[Lock] Batch lock failed — retrying per file.</color>");
                        LogToLockPanel($"<color={SVNColors.Dim}>SVN: {SanitizeForLog(batchEx.Message)}</color>");

                        foreach (string file in toLock)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                using var fileCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                                fileCts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                                await SvnRunner.RunAsync($"lock {QuoteArg(file)}", root, token: fileCts.Token)
                                    .ConfigureAwait(false);

                                commandSuccess++;
                                LogToLockPanel($"<color=#00FF00>[Lock] OK:</color> {SanitizeForLog(Path.GetFileName(file))}");
                            }
                            catch (OperationCanceledException)
                            {
                                LogToLockPanel($"<color=#991B1B>[Lock] TIMEOUT:</color> {SanitizeForLog(Path.GetFileName(file))}");
                            }
                            catch (Exception ex)
                            {
                                LogToLockPanel($"<color=#FFAA00>[Lock] FAILED:</color> {SanitizeForLog(Path.GetFileName(file))} — {SanitizeForLog(ex.Message)}");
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
                        $"protected file(s) {scopeLabel} — server verification unavailable. " +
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
        // TIMEOUT HELPER
        // =====================================================================

        private static async Task<T> RunWithTimeoutAsync<T>(Func<Task<T>> operation, TimeSpan timeout)
        {
            if (operation == null)
                throw new ArgumentNullException(nameof(operation));

            Task<T> task = operation();
            Task completed = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);

            if (completed != task)
                throw new TimeoutException();

            return await task.ConfigureAwait(false);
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
                scopeError = "No scope given — enter a folder path or '.' for the whole working copy.";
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
                    scopeError = $"Scope folder is OUTSIDE the working copy: {s} — nothing locked.";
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

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                await SvnRunner.RunAsync(cmd, root, token: cts.Token).ConfigureAwait(false);

                SVNStatus.ClearLockCache();
                PostToMainThread(() => ClearLockCommentInput());
                await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                LogToLockPanel($"<color=green>Locked:</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel($"<color=red>[Lock Timeout]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}");
                return false;
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=red>[Lock Error]:</color> {SanitizeForLog(Path.GetFileName(fullPath))} — {SanitizeForLog(ex.Message)}");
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

                LogToLockPanel($"<color=#00E5FF>[Unlock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                try
                {
                    await SvnRunner.RunAsync($"unlock {QuoteArg(absolutePath)}", root, token: cts.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (IsNotLockedError(ex))
                {
                    LogToLockPanel(
                        $"<color=#FFA500>[Unlock]</color> {SanitizeForLog(Path.GetFileName(absolutePath))} " +
                        "was not locked (cache was stale).");
                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                    return true;
                }
                catch (Exception ex) when (IsForeignLockError(ex))
                {
                    string owner = ExtractLockOwnerFromError(ex.Message);
                    LogToLockPanel(
                        $"<color=#8B0000>[Unlock] Refused:</color> {SanitizeForLog(Path.GetFileName(absolutePath))} " +
                        $"is now locked by <b>{SanitizeForLog(owner ?? "another user")}</b>. Use Steal.");
                    SVNStatus.ClearLockCache();
                    await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());
                    return false;
                }

                SVNStatus.ClearLockCache();
                await RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                LogToLockPanel($"<color=green>Unlocked:</color> {SanitizeForLog(Path.GetFileName(absolutePath))}");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel($"<color=red>[Unlock Timeout]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}");
                return false;
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=red>[Unlock Error]:</color> {SanitizeForLog(Path.GetFileName(fullPath))} — {SanitizeForLog(ex.Message)}");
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

                LogToLockPanel($"<color=#8B0000>[Steal]</color> {SanitizeForLog(Path.GetFileName(absolutePath))} — taking over the lock...");

                using (var unlockCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    unlockCts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                    try
                    {
                        await SvnRunner.RunAsync($"unlock --force {QuoteArg(absolutePath)}", root, token: unlockCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsNotLockedError(ex))
                    {
                    }
                    catch (Exception ex)
                    {
                        SVNStatus.ClearLockCache();
                        LogToLockPanel(
                            $"<color=#991B1B>[Steal] Unlock failed:</color> {SanitizeForLog(Path.GetFileName(absolutePath))} — {SanitizeForLog(ex.Message)}");
                        return false;
                    }
                }

                string lockCmd = string.IsNullOrEmpty(safeComment)
                    ? $"lock {QuoteArg(absolutePath)}"
                    : $"lock -m {QuoteArg(safeComment)} {QuoteArg(absolutePath)}";

                using (var lockCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    lockCts.CancelAfter(TimeSpan.FromSeconds(CommandTimeoutSeconds));
                    try
                    {
                        await SvnRunner.RunAsync(lockCmd, root, token: lockCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        SVNStatus.ClearLockCache();
                        try { await RefreshLockCacheAsync(true, token).ConfigureAwait(false); } catch { }
                        PostToMainThread(() => svnManager?.GetModule<SVNStatus>()?.RefreshVisibleUIOnly());

                        LogToLockPanel(
                            $"<color=#991B1B>[Steal] UNLOCK succeeded but LOCK failed:</color> {SanitizeForLog(Path.GetFileName(absolutePath))} — {SanitizeForLog(ex.Message)}\n" +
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
                LogToLockPanel($"<color=red>[Steal Timeout]:</color> {SanitizeForLog(Path.GetFileName(fullPath))}");
                return false;
            }
            catch (Exception ex)
            {
                SVNStatus.ClearLockCache();
                LogToLockPanel($"<color=red>[Steal Error]:</color> {SanitizeForLog(Path.GetFileName(fullPath))} — {SanitizeForLog(ex.Message)}");
                return false;
            }
            finally
            {
                ExitProcessing();
            }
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
                || m.IndexOf("W160039", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("E160039", StringComparison.OrdinalIgnoreCase) >= 0
                || m.IndexOf("W160042", StringComparison.OrdinalIgnoreCase) >= 0;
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
