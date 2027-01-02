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

        internal readonly object _discoveryLock = new object();
        internal Task<string[]> _branchesFetchTask;
        internal Task<string[]> _tagsFetchTask;
        internal string _branchesCacheUrl;
        internal string _tagsCacheUrl;
        internal DateTime _branchesCacheUtc = DateTime.MinValue;
        internal DateTime _tagsCacheUtc = DateTime.MinValue;

        private int _disposed;
        private int _projectChangeGeneration;

        internal int _isMergingFlag;

        internal volatile string _cachedRepoRoot;
        internal volatile string _cachedWcRoot;
        internal volatile bool _obstructionsJustDeleted;
        internal volatile bool _hadLocalChangesBeforeMerge;
        internal volatile bool _mergeCommandStarted;
        internal CancellationTokenSource _mergeCts;
        internal volatile string _mergeOperationDir;

        // Cache keys: a cached repo/WC root is only valid for the
        // WorkingDir it was resolved from. Without this, a manual
        // WorkingDir change (no OnProjectChanged) silently reused the
        // previous project's roots and snapshot.
        private volatile string _cachedRepoRootWorkingDir;
        private volatile string _snapshotLoadedWcRoot;

        internal readonly SvnMergeSnapshotManager _snapshotManager;

        internal SVNManager SVNManager => base.svnManager;
        internal SVNUI SVNUI => base.svnUI;

        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        private static readonly StringComparison PathComparison =
            Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        public SVNMerge(SVNUI ui, SVNManager manager)
            : base(ui, manager)
        {
            // Snapshot path must resolve from the operation anchor first:
            // WorkingDir may be a container holding several checkouts,
            // and after a project change it already points at the new
            // project while the old operation is still cleaning up.
            _snapshotManager = new SvnMergeSnapshotManager(
                () => !string.IsNullOrWhiteSpace(_mergeOperationDir)
                    ? _mergeOperationDir
                    : (_cachedWcRoot ?? svnManager?.WorkingDir),
                msg => LogInfo(msg),
                msg => LogWarning(msg));

            if (manager != null)
                manager.OnProjectChanged += OnProjectChangedHandler;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Interlocked.Increment(ref _projectChangeGeneration);

            if (svnManager != null)
                svnManager.OnProjectChanged -= OnProjectChangedHandler;

            // No dry-run result may reach a torn-down UI.
            OnDryRunCompleted = null;

            ClearDiscoveryInstanceCache();

            // Cancel the active operation, but do not clear its flags,
            // operation dir or snapshot memory here: the session cleanup
            // still needs them to decide what may be reverted.
            SVNShared.CancelAndDisposeLater(
                Interlocked.Exchange(ref _mergeCts, null));
        }

        public Task CancelMerge()
        {
            CancellationTokenSource cts = Volatile.Read(ref _mergeCts);

            if (cts == null)
            {
                LogWarning("[Merge] Cancel requested, but no merge operation is running.");
                return Task.CompletedTask;
            }

            try
            {
                cts.Cancel();
                LogWarning("[Merge] Cancel requested by user.");
            }
            catch (ObjectDisposedException)
            {
                LogWarning("[Merge] Cancel requested, but the operation already finished.");
            }
            catch (AggregateException ex)
            {
                // A cancellation callback threw; cancellation was still
                // requested for the remaining callbacks.
                LogWarning("[Merge] Cancel requested; a cancellation callback failed: " +
                           ex.GetBaseException().Message);
            }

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
                            StringComparison.Ordinal))
                    {
                        return _cachedSshConfigOption;
                    }

                    string sshArgs = "-o BatchMode=yes -o StrictHostKeyChecking=no";

                    if (!string.IsNullOrWhiteSpace(currentKey))
                    {
                        string normalizedKey = currentKey
                            .Trim()
                            .Replace('\\', '/')
                            .Replace("\"", "\\\"");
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
            if (IsDisposed)
                return;

            MergeFileResult safeResult = result ?? new MergeFileResult();
            safeResult.Files ??= new List<MergeFileInfo>();
            safeResult.SkippedPaths ??= new List<string>();

            Action<MergeFileResult> handler = OnDryRunCompleted;
            if (handler == null)
                return;

            // FIX: kazdy subskrybent osobna akcja dispatchera, zeby budzet
            // klatki mogl ich rozdzielic. Izolacja bledow jak wczesniej.
            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                var target = (Action<MergeFileResult>)subscriber;
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (IsDisposed)
                        return;

                    try
                    {
                        target(safeResult);
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            LogWarning("[DryRun] Result handler failed: " + ex.Message);
                        }
                        catch
                        {
                        }
                    }
                });
            }
        }

        internal void OnProjectChangedHandler(SVNProject project)
        {
            if (IsDisposed)
                return;

            int generation = Interlocked.Increment(ref _projectChangeGeneration);

            CancellationTokenSource activeCts = Volatile.Read(ref _mergeCts);
            bool operationActive = activeCts != null;

            if (operationActive)
            {
                // The operation captured the old project's anchor, flags
                // and snapshot. Clearing them here would make its cancel
                // cleanup revert (or skip reverting) the wrong working
                // copy, so only request cancellation and let the session
                // finish with its own state intact.
                try
                {
                    activeCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (AggregateException)
                {
                }

                LogWarning(
                    "[Merge] Project changed during an operation; " +
                    "cancellation requested. Wait for cleanup before " +
                    "running merge operations in the new project.");
            }

            string workingDir = project?.workingDir ?? svnManager?.WorkingDir;

            // FIX: czyszczenie cache i auto-anchor robia IO na dysku.
            // W handlerze kosztowaly okolo 6 ms klatki, wiec ida w tlo.
            // Synchronicznie zostaje tylko generacja i anulowanie powyzej.
            _ = Task.Run(() =>
            {
                if (IsDisposed ||
                    generation != Volatile.Read(ref _projectChangeGeneration))
                {
                    return;
                }

                if (!operationActive)
                {
                    // Snapshot jest per working copy (.svn/merge_snapshot.json).
                    // Przy zmianie projektu czyscimy tylko pamiec, nie kasujemy
                    // pliku z poprzedniego WC.
                    _snapshotManager?.ClearRollbackSnapshot(deleteDisk: false);
                    _snapshotLoadedWcRoot = null;
                    _cachedWcRoot = null;
                    _mergeOperationDir = null;
                    _obstructionsJustDeleted = false;
                    _hadLocalChangesBeforeMerge = false;
                    _mergeCommandStarted = false;
                }

                _cachedRepoRoot = null;
                _cachedRepoRootWorkingDir = null;

                ClearDiscoveryInstanceCache();

                lock (_sshCacheLock)
                {
                    _cachedSshConfigOption = null;
                    _lastCachedKeyPath = null;
                }

                SvnPathSettings.InvalidateCache();
                SvnMergeDiscovery.ResetStatsLog();

                if (operationActive)
                    return;

                if (!string.IsNullOrWhiteSpace(workingDir))
                    _ = EnsureAutoAnchorAfterProjectChangeAsync(workingDir, generation);
            });
        }

        private void ClearDiscoveryInstanceCache()
        {
            lock (_discoveryLock)
            {
                _branchesCacheValid = false;
                _cachedBranches = null;
                _branchesCacheUrl = null;
                _branchesCacheUtc = DateTime.MinValue;
                _branchesFetchTask = null;

                _tagsCacheValid = false;
                _cachedTags = null;
                _tagsCacheUrl = null;
                _tagsCacheUtc = DateTime.MinValue;
                _tagsFetchTask = null;
            }
        }

        private async Task EnsureAutoAnchorAfterProjectChangeAsync(
            string workingDir,
            int generation)
        {
            try
            {
                string operationDir = await SvnPathSettings
                    .EnsureAnchorAsync(workingDir)
                    .ConfigureAwait(false);

                if (generation != Volatile.Read(ref _projectChangeGeneration) ||
                    IsDisposed ||
                    Volatile.Read(ref _mergeCts) != null)
                {
                    return;
                }

                if (svnManager == null ||
                    !PathsEqual(svnManager.WorkingDir, workingDir))
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(operationDir) ||
                    !Directory.Exists(operationDir))
                {
                    LogWarning(
                        "[Paths] Auto-anchor after project change did not " +
                        "resolve an operation directory.");
                    return;
                }

                _mergeOperationDir = operationDir.Trim();

                string anchor = SvnPathSettings
                    .LoadFor(workingDir)?.WcAnchorLocalPath ?? string.Empty;

                LogInfo($"[Paths] WC anchor auto-set: '{anchor}' ({operationDir})");

                // Load the new WC snapshot from the anchor, not from a
                // container WorkingDir that may not be a checkout at all.
                await EnsureWcRootAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (generation == Volatile.Read(ref _projectChangeGeneration) &&
                    !IsDisposed)
                {
                    LogWarning(
                        $"[Paths] Auto-anchor after project change failed: {ex.Message}");
                }
            }
        }

        // Jedno miejsce w SVNMerge do pobrania katalogu operacji.
        // Nigdy nie zwraca kontenera ^/ tylko dlatego, ze zapisany anchor
        // byl pusty/stary: SvnPathSettings auto-naprawia go i zapisuje.
        internal async Task<string> ResolveAutoAnchorOperationDirAsync(
            CancellationToken token = default)
        {
            if (IsDisposed ||
                svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return null;
            }

            string workingDir = svnManager.WorkingDir.Trim();

            string operationDir = await SvnPathSettings
                .EnsureAnchorAsync(workingDir, token)
                .ConfigureAwait(false);

            // Project changed while resolving: the anchor belongs to the
            // old project and must not become the new project's anchor.
            if (IsDisposed ||
                svnManager == null ||
                !PathsEqual(svnManager.WorkingDir, workingDir))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(operationDir))
                _mergeOperationDir = operationDir.Trim();

            return operationDir;
        }

        internal string EnsureRepoRoot()
        {
            string workingDir = svnManager?.WorkingDir?.Trim();

            if (!string.IsNullOrWhiteSpace(_cachedRepoRoot) &&
                PathsEqual(_cachedRepoRootWorkingDir, workingDir))
            {
                return _cachedRepoRoot;
            }

            _cachedRepoRoot = null;
            _cachedRepoRootWorkingDir = null;

            if (svnManager == null || string.IsNullOrWhiteSpace(workingDir))
                return null;

            try
            {
                string root = NormalizeRepoRoot(svnManager.GetRepoRoot());

                if (root != null &&
                    PathsEqual(svnManager.WorkingDir, workingDir))
                {
                    _cachedRepoRoot = root;
                    _cachedRepoRootWorkingDir = workingDir;
                    return root;
                }
            }
            catch (Exception ex)
            {
                LogWarning($"[SVNMerge] GetRepoRoot failed: {ex.Message}");
            }

            return null;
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

            string workingDir = svnManager.WorkingDir.Trim();
            string infoDir = PreferredInfoDir(workingDir);

            try
            {
                string output = await SvnRunner.RunAsync(
                        "info --show-item repos-root-url",
                        infoDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                root = NormalizeRepoRoot(output);

                if (root == null)
                    return null;

                // Return the resolved root even if the project changed
                // meanwhile (callers re-check WorkingDir), but never
                // cache it as the new project's root.
                if (!IsDisposed &&
                    svnManager != null &&
                    PathsEqual(svnManager.WorkingDir, workingDir))
                {
                    _cachedRepoRoot = root;
                    _cachedRepoRootWorkingDir = workingDir;
                }

                return root;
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
            if (IsDisposed ||
                svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return;
            }

            string workingDir = svnManager.WorkingDir.Trim();
            string infoDir = PreferredInfoDir(workingDir);
            string cachedRoot = _cachedWcRoot?.Trim();

            if (IsUsableWcRoot(cachedRoot, workingDir, infoDir))
            {
                LoadSnapshotForWcRoot(cachedRoot);
                return;
            }

            _cachedWcRoot = null;

            try
            {
                string result = await SvnRunner.RunAsync(
                        "info --show-item wc-root",
                        infoDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                string wcRoot = NormalizeLocalPath(result);

                if (wcRoot == null || !Directory.Exists(wcRoot))
                    return;

                if (IsDisposed ||
                    svnManager == null ||
                    !PathsEqual(svnManager.WorkingDir, workingDir))
                {
                    return;
                }

                _cachedWcRoot = wcRoot;
                LoadSnapshotForWcRoot(wcRoot);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Best effort only: operations resolve the anchor and
                // snapshot again from their own context.
            }
        }

        private void LoadSnapshotForWcRoot(string wcRoot)
        {
            if (string.IsNullOrWhiteSpace(wcRoot) || _snapshotManager == null)
                return;

            if (PathsEqual(_snapshotLoadedWcRoot, wcRoot) &&
                _snapshotManager.HasRollbackPoint)
            {
                return;
            }

            // LoadFromFile clears memory when this WC has no snapshot,
            // so a rollback point from another WC cannot survive here.
            _snapshotManager.LoadFromFile();
            _snapshotLoadedWcRoot = wcRoot.Trim();
        }

        private string PreferredInfoDir(string workingDir)
        {
            string operationDir = _mergeOperationDir?.Trim();

            if (!string.IsNullOrWhiteSpace(operationDir) &&
                Directory.Exists(operationDir) &&
                IsPathRelated(operationDir, workingDir))
            {
                return operationDir;
            }

            return workingDir;
        }

        private static bool IsUsableWcRoot(
            string wcRoot,
            string workingDir,
            string infoDir)
        {
            return !string.IsNullOrWhiteSpace(wcRoot) &&
                   Directory.Exists(wcRoot) &&
                   (IsPathRelated(wcRoot, workingDir) ||
                    IsPathRelated(wcRoot, infoDir));
        }

        private static string NormalizeRepoRoot(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string root = value.Trim().TrimEnd('/');

            if (root.Any(char.IsControl) ||
                root.Any(char.IsWhiteSpace) ||
                !root.Contains("://") ||
                !string.IsNullOrEmpty(
                    SvnMergeCommandRunner.ExtractSvnError(root)))
            {
                return null;
            }

            return root;
        }

        private static string NormalizeLocalPath(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string path = value.Trim();

            if (path.Any(char.IsControl) ||
                path.IndexOf('\n') >= 0 ||
                path.IndexOf('\r') >= 0 ||
                !string.IsNullOrEmpty(
                    SvnMergeCommandRunner.ExtractSvnError(path)))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(path).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return null;
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            return string.Equals(
                NormalizePathForCompare(left),
                NormalizePathForCompare(right),
                PathComparison);
        }

        private static string NormalizePathForCompare(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string trimmed = path.Trim().Replace('\\', '/').TrimEnd('/');
            return trimmed.Length == 0 ? "/" : trimmed;
        }

        private static bool IsPathRelated(string path, string other)
        {
            string a = NormalizePathForCompare(path);
            string b = NormalizePathForCompare(other);

            if (a.Length == 0 || b.Length == 0)
                return false;

            return string.Equals(a, b, PathComparison) ||
                   a.StartsWith(b + "/", PathComparison) ||
                   b.StartsWith(a + "/", PathComparison);
        }

        internal bool IsReady()
        {
            if (IsDisposed || svnManager == null)
                return false;

            string workingDir = svnManager.WorkingDir;

            return !string.IsNullOrWhiteSpace(workingDir) &&
                   Directory.Exists(workingDir.Trim());
        }

        internal static string Normalize(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return string.Empty;

            string trimmed = url.Trim().TrimEnd('/');

            int schemeIndex = trimmed.IndexOf("://", StringComparison.Ordinal);
            if (schemeIndex < 0)
                return NormalizePercentEncoding(trimmed);

            int authorityStart = schemeIndex + 3;
            int pathStart = trimmed.IndexOf('/', authorityStart);

            string scheme = trimmed.Substring(0, schemeIndex).ToLowerInvariant();
            string authority = pathStart < 0
                ? trimmed.Substring(authorityStart)
                : trimmed.Substring(authorityStart, pathStart - authorityStart);
            string path = pathStart < 0
                ? string.Empty
                : trimmed.Substring(pathStart);

            return scheme + "://" +
                   NormalizeAuthority(authority, scheme) +
                   NormalizePercentEncoding(path);
        }

        private static string NormalizeAuthority(string authority, string scheme)
        {
            string userInfo = string.Empty;
            string hostPort = authority;

            int atIndex = authority.LastIndexOf('@');
            if (atIndex >= 0)
            {
                // Userinfo is case-sensitive; only the host is not.
                userInfo = authority.Substring(0, atIndex + 1);
                hostPort = authority.Substring(atIndex + 1);
            }

            string host = hostPort;
            string port = string.Empty;

            if (hostPort.StartsWith("[", StringComparison.Ordinal))
            {
                int closeIndex = hostPort.IndexOf(']');
                if (closeIndex >= 0)
                {
                    host = hostPort.Substring(0, closeIndex + 1);
                    if (closeIndex + 1 < hostPort.Length &&
                        hostPort[closeIndex + 1] == ':')
                    {
                        port = hostPort.Substring(closeIndex + 2);
                    }
                }
            }
            else
            {
                int colonIndex = hostPort.LastIndexOf(':');
                if (colonIndex >= 0)
                {
                    host = hostPort.Substring(0, colonIndex);
                    port = hostPort.Substring(colonIndex + 1);
                }
            }

            if ((scheme == "http" && port == "80") ||
                (scheme == "https" && port == "443") ||
                (scheme == "svn" && port == "3690"))
            {
                port = string.Empty;
            }

            return userInfo +
                   host.ToLowerInvariant() +
                   (port.Length == 0 ? string.Empty : ":" + port);
        }

        private static string NormalizePercentEncoding(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('%') < 0)
                return value ?? string.Empty;

            var result = new System.Text.StringBuilder(value.Length);

            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] == '%' &&
                    i + 2 < value.Length &&
                    IsHex(value[i + 1]) &&
                    IsHex(value[i + 2]))
                {
                    int decoded = HexValue(value[i + 1]) * 16 +
                                  HexValue(value[i + 2]);
                    char decodedChar = (char)decoded;

                    // Decode only unreserved ASCII: %2F must stay a
                    // slash inside one segment, not become a separator.
                    if (IsUnreserved(decodedChar))
                    {
                        result.Append(decodedChar);
                    }
                    else
                    {
                        result.Append('%');
                        result.Append(char.ToUpperInvariant(value[i + 1]));
                        result.Append(char.ToUpperInvariant(value[i + 2]));
                    }

                    i += 2;
                    continue;
                }

                result.Append(value[i]);
            }

            return result.ToString();
        }

        private static bool IsHex(char c)
        {
            return (c >= '0' && c <= '9') ||
                   (c >= 'a' && c <= 'f') ||
                   (c >= 'A' && c <= 'F');
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            return c - 'A' + 10;
        }

        private static bool IsUnreserved(char c)
        {
            return (c >= 'A' && c <= 'Z') ||
                   (c >= 'a' && c <= 'z') ||
                   (c >= '0' && c <= '9') ||
                   c == '-' || c == '.' || c == '_' || c == '~';
        }

        internal bool TryEnterMerging()
        {
            if (IsDisposed)
            {
                LogWarning("[Merge] SVNMerge is disposed.");
                return false;
            }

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

        // null = blad, empty array = folder istnieje, ale jest pusty.
        // Tylko katalogi: plik pod branches/ nie jest branchem.
        internal async Task<string[]> GetRepoListAsync(
            string url,
            CancellationToken token = default)
        {
            if (IsDisposed ||
                string.IsNullOrWhiteSpace(url) ||
                svnManager == null ||
                string.IsNullOrWhiteSpace(svnManager.WorkingDir))
            {
                return null;
            }

            string workingDir = svnManager.WorkingDir.Trim();
            string listUrl = url.Trim();

            try
            {
                string command =
                    $"list {SvnMergeUrlResolver.EscapeSvnArg(listUrl)} --non-interactive";

                string output = await SvnRunner.RunAsync(
                        command,
                        workingDir,
                        false,
                        token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output))
                    return Array.Empty<string>();

                string svnError =
                    SvnMergeCommandRunner.ExtractSvnError(output);

                if (!string.IsNullOrEmpty(svnError))
                {
                    LogWarning($"[SVN] Failed to list '{listUrl}': {svnError}");
                    return null;
                }

                return output
                    .Split(
                        new[] { '\r', '\n' },
                        StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim())
                    // svn list marks directories with a trailing '/'.
                    .Where(x => x.EndsWith("/", StringComparison.Ordinal))
                    .Select(x => x.TrimEnd('/'))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Where(x => x.IndexOf('/') < 0 &&
                                x.IndexOf('\\') < 0)
                    .Where(x => !x.StartsWith("*", StringComparison.Ordinal))
                    .Where(x => !x.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase))
                    .Where(x => !x.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                    // Repository names are case-sensitive: Foo and foo
                    // are two different branches.
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(x => x, StringComparer.Ordinal)
                    .ToArray();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarning($"[SVN] Failed to list '{listUrl}': {ex.Message}");
                return null;
            }
        }

        internal async Task<bool> HasPendingMergeChanges(
            CancellationToken token = default)
        {
            // Bez katalogu = katalog anchora, nie WorkingDir. Inaczej przy
            // checkoucie ^/ status obejmowalby trunk + branches + tags.
            try
            {
                string operationDir = await ResolveAutoAnchorOperationDirAsync(token)
                    .ConfigureAwait(false);

                return await HasPendingMergeChanges(operationDir, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogWarning($"[Merge] Auto-anchor failed: {ex.Message}");
                return true;
            }
        }

        internal async Task<bool> HasPendingMergeChanges(
            string workingDirectory,
            CancellationToken token = default)
        {
            // One status implementation: -q, tree conflicts and
            // fail-closed behaviour live in SvnMergeGuard.
            return await SvnMergeGuard
                .HasPendingChangesAsync(workingDirectory, token)
                .ConfigureAwait(false);
        }

        internal async Task RefreshResolveUI()
        {
            if (IsDisposed || svnManager == null)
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
            string operationDir = _mergeOperationDir?.Trim();

            if (string.IsNullOrWhiteSpace(operationDir) ||
                !Directory.Exists(operationDir))
            {
                // Never resolve a fresh anchor here and revert it: after
                // a switch/project change it may be a different branch
                // than the one the merge command ran in.
                LogWarning(
                    "[SafeCleanup] Operation directory is unknown; " +
                    "automatic revert skipped. Nothing was reverted.");
                return;
            }

            // Guard verifies the branch root, expected repo path,
            // local-changes flag and timeouts in one place.
            await SvnMergeGuard
                .SafeCleanupAfterCancelAsync(this, operationDir)
                .ConfigureAwait(false);

            if (PathsEqual(_mergeOperationDir, operationDir))
                _mergeOperationDir = null;
        }

        internal void LogInfoBlock(string title, string message)
        {
            LogBlock(title, message, LogInfo);
        }

        internal void LogSuccessBlock(string title, string message)
        {
            LogBlock(title, message, LogSuccess);
        }

        internal void LogWarningBlock(string title, string message)
        {
            LogBlock(title, message, LogWarning);
        }

        private static void LogBlock(
            string title,
            string message,
            Action<string> log)
        {
            log("====================================");
            log($"[{(string.IsNullOrWhiteSpace(title) ? "LOG" : title.Trim())}]");

            if (!string.IsNullOrEmpty(message))
            {
                foreach (string line in message.Split(
                             new[] { '\r', '\n' },
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    log(line);
                }
            }

            log("====================================");
        }

        // -------------------------------------------------------------
        // Public wrappers kept for UI compatibility. The real work lives
        // in the operation classes; SvnMergeOperations is the same facade
        // with Async names.
        // -------------------------------------------------------------

        public Task ExecuteMerge(string sourceInput, bool isDryRun)
        {
            return SvnMergeOperations.ExecuteMergeAsync(
                this, sourceInput, isDryRun);
        }

        public Task CherryPickMerge(
            string sourceInput,
            string revisionInput,
            bool isDryRun)
        {
            return SvnMergeOperations.CherryPickMergeAsync(
                this, sourceInput, revisionInput, isDryRun);
        }

        public Task ForceMergeFromTrunk(string sourceInput = null)
        {
            return SvnMergeOperations.ForceMergeFromTrunkAsync(
                this, sourceInput);
        }

        public Task UndoLastMerge(bool autoCommit = false)
        {
            return SvnMergeOperations.UndoLastMergeAsync(
                this, autoCommit);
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

        public Task RepairMergeHistory()
        {
            return SvnMergeOperations.RepairMergeHistoryAsync(this);
        }

        public Task<string[]> FetchAvailableBranches(bool force = false)
        {
            return IsDisposed
                ? Task.FromResult(Array.Empty<string>())
                : SvnMergeDiscovery.FetchAvailableBranchesAsync(this, force);
        }

        public Task<string[]> FetchAvailableTags(bool force = false)
        {
            return IsDisposed
                ? Task.FromResult(Array.Empty<string>())
                : SvnMergeDiscovery.FetchAvailableTagsAsync(this, force);
        }

        public Task RefreshIfEmpty()
        {
            return IsDisposed
                ? Task.CompletedTask
                : SvnMergeDiscovery.RefreshIfEmptyAsync(this);
        }

        public Task RefreshBranchesAndTagsIfEmpty()
        {
            return RefreshIfEmpty();
        }

        public void InvalidateDiscoveryCache()
        {
            SvnMergeDiscovery.InvalidateCache(this);
        }

        // -------------------------------------------------------------
        // DTOs kept on SVNMerge for compatibility with the parser/UI.
        // -------------------------------------------------------------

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
