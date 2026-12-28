using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;

namespace SVN.Core
{
    public class SVNMerge : SVNBase, IDisposable
    {
        public event Action<MergeFileResult> OnDryRunCompleted;

        internal static string _cachedSshConfigOption;
        internal static string _lastCachedKeyPath;
        private static readonly object _sshCacheLock = new object();

        internal float _lastRevertToHeadClickTime = -10f;
        internal float _lastForceMergeClickTime = -10f;
        internal float _lastRepairMergeClickTime = -10f;

        internal volatile bool _branchesCacheValid;
        internal volatile string[] _cachedBranches;
        internal int _isFetchingBranchesFlag;

        internal volatile bool _tagsCacheValid;
        internal volatile string[] _cachedTags;
        internal int _isFetchingTagsFlag;

        private int _disposed;

        internal int _isMergingFlag;

        internal volatile string _cachedRepoRoot;
        internal volatile string _cachedWcRoot;
        internal volatile bool _obstructionsJustDeleted;
        internal volatile bool _hadLocalChangesBeforeMerge;
        internal volatile bool _mergeCommandStarted;
        internal CancellationTokenSource _mergeCts;

        internal readonly SvnMergeSnapshotManager _snapshotManager;

        internal SVNManager SVNManager => base.svnManager;
        internal SVNUI SVNUI => base.svnUI;

        public SVNMerge(SVNUI ui, SVNManager manager)
            : base(ui, manager)
        {
            _snapshotManager = new SvnMergeSnapshotManager(
                () => _cachedWcRoot,
                msg => LogInfo(msg),
                msg => LogWarning(msg));

            if (manager != null)
                manager.OnProjectChanged += OnProjectChangedHandler;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (svnManager != null)
                svnManager.OnProjectChanged -= OnProjectChangedHandler;

            SVNShared.CancelAndDisposeLater(
                Interlocked.Exchange(ref _mergeCts, null));
        }

        public Task CancelMerge()
        {
            var cts = Volatile.Read(ref _mergeCts);

            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            LogWarning("[Merge] Cancel requested by user.");
            return Task.CompletedTask;
        }

        protected override TMP_Text GetConsole()
        {
            return svnUI?.MergeConsoleText;
        }

        internal static string SshConfigOption
        {
            get
            {
                lock (_sshCacheLock)
                {
                    string currentKey = SvnRunner.KeyPath;

                    if (_cachedSshConfigOption != null &&
                        string.Equals(
                            _lastCachedKeyPath,
                            currentKey,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return _cachedSshConfigOption;
                    }

                    string sshArgs = "-o BatchMode=yes -o StrictHostKeyChecking=no";

                    if (!string.IsNullOrWhiteSpace(currentKey))
                    {
                        string normalizedKey = currentKey.Replace('\\', '/').Replace("\"", "\\\"");
                        sshArgs = $"-i \\\"{normalizedKey}\\\" {sshArgs}";
                    }

                    _cachedSshConfigOption =
                        $"--config-option config:tunnels:ssh=\"ssh {sshArgs}\" ";

                    _lastCachedKeyPath = currentKey;
                    return _cachedSshConfigOption;
                }
            }
        }

        internal void RaiseDryRunCompleted(MergeFileResult result)
        {
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                OnDryRunCompleted?.Invoke(result);
            });
        }

        internal void OnProjectChangedHandler(SVNProject project)
        {
            _snapshotManager?.ClearRollbackSnapshot();

            _cachedRepoRoot = null;
            _cachedWcRoot = null;

            _branchesCacheValid = false;
            _cachedBranches = null;

            _tagsCacheValid = false;
            _cachedTags = null;

            _obstructionsJustDeleted = false;
            _hadLocalChangesBeforeMerge = false;
            _mergeCommandStarted = false;

            lock (_sshCacheLock)
            {
                _cachedSshConfigOption = null;
                _lastCachedKeyPath = null;
            }
        }

        internal string EnsureRepoRoot()
        {
            if (!string.IsNullOrWhiteSpace(_cachedRepoRoot))
                return _cachedRepoRoot;

            if (svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return null;
            }

            try
            {
                string root = svnManager.GetRepoRoot()?.Trim().TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(root))
                    _cachedRepoRoot = root;
            }
            catch (Exception ex)
            {
                LogWarning($"[SVNMerge] GetRepoRoot failed: {ex.Message}");
            }

            return _cachedRepoRoot;
        }

        internal async Task<string> GetRepoRootSafeAsync(
            CancellationToken token = default)
        {
            string root = EnsureRepoRoot();

            if (!string.IsNullOrWhiteSpace(root))
                return root;

            if (svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return null;
            }

            try
            {
                string output = await SvnRunner.RunAsync(
                        "info --show-item repos-root-url",
                        svnManager.WorkingDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(output))
                {
                    _cachedRepoRoot = output.Trim().TrimEnd('/');
                    return _cachedRepoRoot;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarning($"[SVNMerge] Read repository root failed: {ex.Message}");
            }

            return null;
        }

        internal async Task EnsureWcRootAsync(
            CancellationToken token = default)
        {
            if (!string.IsNullOrWhiteSpace(_cachedWcRoot))
                return;

            if (svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return;
            }

            try
            {
                string result = await SvnRunner.RunAsync(
                        "info --show-item wc-root",
                        svnManager.WorkingDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(result))
                {
                    string trimmed = result.Trim();
                    if (!trimmed.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) &&
                        !trimmed.StartsWith("svn: W", StringComparison.OrdinalIgnoreCase))
                    {
                        _cachedWcRoot = trimmed;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
            }
        }

        internal bool IsReady()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            if (svnManager == null)
                return false;

            if (string.IsNullOrWhiteSpace(svnManager.WorkingDir))
                return false;

            if (!Directory.Exists(svnManager.WorkingDir))
                return false;

            return true;
        }

        internal static string Normalize(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return string.Empty;

            string trimmed = url.Trim().TrimEnd('/');

            int schemeIndex = trimmed.IndexOf(':');
            if (schemeIndex < 0)
                return trimmed;

            int hostStart = schemeIndex + 1;
            if (hostStart + 1 >= trimmed.Length ||
                trimmed[hostStart] != '/' ||
                trimmed[hostStart + 1] != '/')
                return trimmed;

            int hostEnd = trimmed.IndexOf('/', hostStart + 2);
            if (hostEnd < 0)
                return trimmed.ToLowerInvariant();

            string schemeAndHost = trimmed.Substring(0, hostEnd).ToLowerInvariant();
            string path = trimmed.Substring(hostEnd);
            return schemeAndHost + path;
        }

        internal bool TryEnterMerging()
        {
            if (Interlocked.CompareExchange(
                    ref _isMergingFlag, 1, 0) != 0)
            {
                LogWarning("[Merge] Operation already in progress.");
                return false;
            }

            return true;
        }

        internal void ExitMerging()
        {
            Interlocked.Exchange(ref _isMergingFlag, 0);
        }

        internal async Task<string[]> GetRepoListAsync(
            string url,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(url) ||
                svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return Array.Empty<string>();
            }

            try
            {
                string command =
                    $"list {SvnMergeUrlResolver.EscapeSvnArg(url)} --non-interactive";

                string output = await SvnRunner.RunAsync(
                        command,
                        svnManager.WorkingDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output))
                    return Array.Empty<string>();

                return output
                    .Split(
                        new[] { '\r', '\n' },
                        StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().TrimEnd('/'))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Where(x => !x.StartsWith("*", StringComparison.Ordinal))
                    .Where(x => !x.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase))
                    .Where(x => !x.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarning($"[SVN] Failed to list '{url}': {ex.Message}");
                return Array.Empty<string>();
            }
        }

        internal async Task<bool> HasPendingMergeChanges(
            CancellationToken token = default)
        {
            if (svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return true;
            }

            try
            {
                string status = await SvnRunner.RunAsync(
                        "status --depth=infinity",
                        svnManager.WorkingDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(status))
                    return false;

                foreach (string line in status.Split(
                             new[] { '\r', '\n' },
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("Performing status on external item", StringComparison.Ordinal))
                        continue;

                    if (line.StartsWith("Status against revision", StringComparison.Ordinal))
                        continue;

                    if (line.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                        return true;

                    if (line.Length < 2)
                        continue;

                    char c0 = line[0];
                    char c1 = line[1];

                    if (c0 == 'X' || c0 == 'I' || c0 == '?')
                        continue;

                    if (c0 != ' ' || c1 != ' ')
                        return true;

                    if (line.Length > 6 && line[6] == 'C')
                        return true;
                }

                return false;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return true;
            }
        }

        internal async Task RefreshResolveUI()
        {
            if (svnManager == null)
                return;

            try
            {
                await svnManager.RefreshStatus().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogWarning($"[RefreshResolveUI] {ex.Message}");
            }
        }

        internal async Task SafeCleanupAfterCancel()
        {
            if (svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                LogWarning("[SafeCleanup] Working directory is unavailable.");
                return;
            }

            try
            {
                if (_hadLocalChangesBeforeMerge)
                {
                    LogWarning(
                        "[SafeCleanup] Local changes existed before merge; " +
                        "automatic revert skipped.");

                    using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    {
                        await SvnRunner.RunAsync(
                                "cleanup",
                                svnManager.WorkingDir,
                                true,
                                timeoutCts.Token)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                if (!_mergeCommandStarted)
                {
                    LogInfo(
                        "[SafeCleanup] Cancelled before merge command " +
                        "started; nothing to revert.");

                    using (var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    {
                        await SvnRunner.RunAsync(
                                "cleanup",
                                svnManager.WorkingDir,
                                true,
                                cleanupCts.Token)
                            .ConfigureAwait(false);
                    }

                    return;
                }

                LogWarning("[SafeCleanup] Reverting unfinished merge changes...");

                try
                {
                    using (var revertCts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    {
                        await SvnRunner.RunAsync(
                                "revert --depth=infinity .",
                                svnManager.WorkingDir,
                                true,
                                revertCts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception revertEx)
                {
                    LogWarning($"[SafeCleanup] Revert failed: {revertEx.Message}");
                }

                try
                {
                    using (var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    {
                        await SvnRunner.RunAsync(
                                "cleanup",
                                svnManager.WorkingDir,
                                true,
                                cleanupCts.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception cleanupEx)
                {
                    LogWarning($"[SafeCleanup] Cleanup failed: {cleanupEx.Message}");
                }

                LogInfo("[SafeCleanup] Working copy cleanup finished.");
            }
            catch (Exception ex)
            {
                LogWarning($"[SafeCleanup] {ex.Message}");
            }
            finally
            {
                _mergeCommandStarted = false;
                _hadLocalChangesBeforeMerge = false;
                _obstructionsJustDeleted = false;
            }
        }

        internal void LogInfoBlock(string title, string message)
        {
            LogInfo("====================================");
            LogInfo($"[{title}]");

            if (!string.IsNullOrEmpty(message))
            {
                foreach (var line in message.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                    LogInfo(line);
            }

            LogInfo("====================================");
        }

        internal void LogSuccessBlock(string title, string message)
        {
            LogSuccess("====================================");
            LogSuccess($"[{title}]");

            if (!string.IsNullOrEmpty(message))
            {
                foreach (var line in message.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                    LogSuccess(line);
            }

            LogSuccess("====================================");
        }

        internal void LogWarningBlock(string title, string message)
        {
            LogWarning("====================================");
            LogWarning($"[{title}]");

            if (!string.IsNullOrEmpty(message))
            {
                foreach (var line in message.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries))
                    LogWarning(line);
            }

            LogWarning("====================================");
        }

        public Task ExecuteMerge(string sourceInput, bool isDryRun)
        {
            return SvnMergeOperations.ExecuteMergeAsync(
                this,
                sourceInput,
                isDryRun);
        }

        public Task UndoLastMerge(bool autoCommit = false)
        {
            return SvnMergeOperations.UndoLastMergeAsync(
                this,
                autoCommit);
        }

        public Task CancelLocalMerge()
        {
            return SvnMergeOperations.CancelLocalMergeAsync(this);
        }

        public Task RevertToHead()
        {
            return SvnMergeOperations.RevertToHeadAsync(this);
        }

        public Task CompareWithTrunk()
        {
            return SvnMergeOperations.CompareWithTrunkAsync(this);
        }

        public Task<string[]> FetchAvailableBranches(bool force = false)
        {
            return SvnMergeDiscovery.FetchAvailableBranchesAsync(
                this,
                force);
        }

        public Task<string[]> FetchAvailableTags(bool force = false)
        {
            return SvnMergeDiscovery.FetchAvailableTagsAsync(
                this,
                force);
        }

        public Task RefreshIfEmpty()
        {
            return SvnMergeDiscovery.RefreshIfEmptyAsync(this);
        }

        public Task ForceMergeFromTrunk(string sourceInput = null)
        {
            return SvnMergeOperations.ForceMergeFromTrunkAsync(
                this,
                sourceInput);
        }

        public Task RepairMergeHistory()
        {
            return SvnMergeOperations.RepairMergeHistoryAsync(this);
        }

        public class MergeFileResult
        {
            public List<MergeFileInfo> Files = new List<MergeFileInfo>();
            public List<string> SkippedPaths = new List<string>();

            public int Added;
            public int Updated;
            public int Deleted;
            public int Conflicts;
            public int Skipped;

            public bool MergeInfoUpdated;
            public int RealChanges;
            public bool HasTreeConflicts;
        }

        public class MergeFileInfo
        {
            public char State;
            public string Path;
        }
    }
}
