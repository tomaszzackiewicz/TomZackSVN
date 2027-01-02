using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using UnityEngine;

namespace SVN.Core
{
    public class SVNSnapshot : SVNBase, IDisposable
    {
        private const string SnapshotName = "CurrentSnapshot";
        private const string PatchFileName = SnapshotName + ".patch";
        private const string FilesDirectoryName = SnapshotName + "_Files";
        private const string MetaFileName = SnapshotName + ".meta";
        private const string ManifestFileName = "manifest.json";
        private const long MaxManifestBytes = 50L * 1024L * 1024L;

        private readonly string _rootFolder;
        private CancellationTokenSource _cts;
        private int _processingFlag;
        private int _ownsProcessing;
        private int _disposed;
        private readonly SynchronizationContext _mainThreadContext;

        public SVNSnapshot(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            _mainThreadContext = SynchronizationContext.Current;
            _rootFolder = Path.Combine(SVNPrefs.PersistentDataPath, "SVN_Snapshots");
            Directory.CreateDirectory(_rootFolder);

            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _cts, null));
            GC.SuppressFinalize(this);
        }

        public void Cancel()
        {
            try
            {
                CancellationTokenSource cts = Volatile.Read(ref _cts);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        private bool TryEnterProcessing()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return false;
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1) return false;
            Interlocked.Exchange(ref _ownsProcessing, 1);
            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            if (Interlocked.Exchange(ref _ownsProcessing, 0) == 1)
                IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        private CancellationToken BeginOperation(out CancellationTokenSource cts)
        {
            cts = new CancellationTokenSource();
            CancellationTokenSource previous = Interlocked.Exchange(ref _cts, cts);
            if (previous != null && !ReferenceEquals(previous, cts))
                SVNShared.CancelAndDisposeLater(previous);
            return cts.Token;
        }

        private void EndOperation(CancellationTokenSource cts)
        {
            Interlocked.CompareExchange(ref _cts, null, cts);
            SVNShared.CancelAndDisposeLater(cts);
            ExitProcessing();
        }

        private void PostUI(Action action)
        {
            if (action == null || Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                action();
                return;
            }

            if (_mainThreadContext != null)
            {
                try
                {
                    _mainThreadContext.Post(_ =>
                    {
                        if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                            action();
                    }, null);
                    return;
                }
                catch { }
            }

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                    action();
            });
        }

        private void LogLine(string message)
        {
            PostUI(() => SVNLogBridge.LogLine(message));
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.IndexOf('<') < 0
                ? s
                : s.Replace("<", "<noparse><</noparse>");
        }

        private static string QuoteSvnArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            string escaped = SVNShared.EscapeSvnArg(value);
            if (escaped.Length >= 2 &&
                escaped.StartsWith("\"", StringComparison.Ordinal) &&
                escaped.EndsWith("\"", StringComparison.Ordinal))
            {
                return escaped;
            }
            return "\"" + escaped + "\"";
        }

        private void SafeFireAndForget(Func<Task> operation)
        {
            if (operation == null || Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            _ = FireAndForget(operation);
        }

        private async Task FireAndForget(Func<Task> operation)
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Snapshot] Cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogLine("<color=#FFAA00>[Snapshot] Unhandled:</color> " + EscapeForTMP(ex.Message));
            }
        }

        private string GetProjectFolder()
        {
            return GetProjectFolder(svnManager?.WorkingDir);
        }

        private string GetProjectFolder(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                return _rootFolder;

            string normalized = workingDir.Replace('\\', '/').Trim().TrimEnd('/');

            string hash;
            using (MD5 md5 = MD5.Create())
            {
                byte[] hashBytes = md5.ComputeHash(
                    Encoding.UTF8.GetBytes(normalized.ToUpperInvariant()));
                hash = BitConverter.ToString(hashBytes).Replace("-", "").Substring(0, 10);
            }

            string projectName = Path.GetFileName(normalized);
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(projectName.Length);
            foreach (char c in projectName)
                sb.Append(invalid.Contains(c) ? '_' : c);

            string safeName = sb.ToString();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "Project";
            if (safeName.Length > 40) safeName = safeName.Substring(0, 40);

            return Path.Combine(_rootFolder, safeName + "_" + hash);
        }

        public void ExecuteCreateSnapshot()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            bool unversionedOnly = svnUI?.SnapshotUnversionedOnlyToggle?.isOn ?? false;

            SafeFireAndForget(async () =>
            {
                await CreateSnapshotAsync("Manual", unversionedOnly).ConfigureAwait(false);
            });
        }

        public void ExecuteRestoreSnapshot()
        {
            SafeFireAndForget(async () =>
            {
                await RestoreSnapshotAsync().ConfigureAwait(false);
            });
        }

        public void ExecuteDeleteSnapshot()
        {
            SafeFireAndForget(async () =>
            {
                await DeleteSnapshotAsync().ConfigureAwait(false);
            });
        }

        public Task<bool> CreateSnapshotForRepairAsync(string reason = "Pre-Repair")
        {
            return CreateSnapshotInternalAsync(reason, unversionedOnly: false, allowDegraded: true);
        }

        public Task<bool> CreateSnapshotAsync(string reason = null, bool unversionedOnly = false)
        {
            return CreateSnapshotInternalAsync(reason, unversionedOnly, allowDegraded: false);
        }

        private async Task<bool> CreateSnapshotInternalAsync(
            string reason,
            bool unversionedOnly,
            bool allowDegraded)
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Snapshot] Another operation is already running.</color>");
                return false;
            }

            CancellationToken token = BeginOperation(out CancellationTokenSource cts);
            Stopwatch stopwatch = Stopwatch.StartNew();
            string stagingFolder = null;

            try
            {
                SVNManager manager = svnManager;
                string workingDir = manager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
                {
                    LogLine("<color=#FF9900>[Snapshot] Invalid working directory.</color>");
                    return false;
                }

                workingDir = Path.GetFullPath(workingDir.Trim());
                string projectFolder = GetProjectFolder(workingDir);
                Directory.CreateDirectory(projectFolder);

                if (manager != null)
                    await manager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                if (!IsWorkingDirStillCurrent(workingDir))
                {
                    LogLine("<color=#FFAA00>[Snapshot] Project changed. Snapshot aborted.</color>");
                    return false;
                }

                string wcDbPath = Path.Combine(workingDir, ".svn", "wc.db");
                bool hasWcDb = File.Exists(wcDbPath);
                if (!hasWcDb && !allowDegraded)
                {
                    LogLine("<color=#FFAA00>[Snapshot] Working copy has no .svn/wc.db. Snapshot skipped.</color>");
                    return false;
                }

                EnsureSnapshotLayout(projectFolder);
                SnapshotManifest existingManifest = TryReadManifest(
                    Path.Combine(projectFolder, SnapshotName, ManifestFileName));

                string safeReason = SanitizeSingleLine(reason, "Manual");
                LogLine(
                    "[Snapshot] Creating snapshot (" + EscapeForTMP(safeReason) + ")...\n" +
                    "Destination: " + EscapeForTMP(projectFolder));

                bool degraded = !hasWcDb;
                SvnInfoData info = null;
                string root = workingDir;

                if (hasWcDb)
                {
                    try
                    {
                        info = await GetSvnInfoAsync(workingDir, token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(info.WcRoot))
                            root = Path.GetFullPath(info.WcRoot);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (!allowDegraded)
                            throw;

                        degraded = true;
                        LogLine(
                            "<color=#FFAA00>[Snapshot] svn info failed. Creating degraded repair snapshot: " +
                            EscapeForTMP(ex.Message) + "</color>");
                    }
                }

                List<StatusEntry> statusEntries = new List<StatusEntry>();
                bool statusAvailable = false;

                if (hasWcDb)
                {
                    try
                    {
                        statusEntries = await GetStatusAsync(root, token).ConfigureAwait(false);
                        statusAvailable = true;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (!allowDegraded)
                            throw;

                        degraded = true;
                        LogLine(
                            "<color=#FFAA00>[Snapshot] svn status failed. Creating degraded repair snapshot: " +
                            EscapeForTMP(ex.Message) + "</color>");
                    }
                }

                List<StatusEntry> relevantEntries = ExcludeExternalDescendants(statusEntries);
                int externalCount = relevantEntries.Count(e => e.Item == "external");
                if (externalCount > 0)
                {
                    LogLine(
                        "<color=yellow>[Snapshot] " + externalCount +
                        " external(s) detected. External contents are not included.</color>");
                }

                List<StatusEntry> blocking = relevantEntries
                    .Where(IsBlockingStatus)
                    .ToList();
                if (blocking.Count > 0 && !allowDegraded)
                {
                    LogLine(
                        "<color=#FF4444>[Snapshot] Snapshot aborted. Resolve conflicted/missing/obstructed/locked items first:</color>\n" +
                        EscapeForTMP(string.Join("\n", blocking.Take(20).Select(e => e.Item + " " + e.Path))));
                    return false;
                }
                if (blocking.Count > 0)
                {
                    degraded = true;
                    LogLine(
                        "<color=#FFAA00>[Snapshot] Blocking WC states detected. Repair snapshot will be marked degraded.</color>");
                }

                List<StatusEntry> trackedEntries = relevantEntries
                    .Where(IsTrackedChange)
                    .ToList();
                List<StatusEntry> unversionedEntries = relevantEntries
                    .Where(e => e.Item == "unversioned")
                    .ToList();
                List<string> switchedPaths = relevantEntries
                    .Where(e => e.Switched)
                    .Select(e => e.Path)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (statusAvailable)
                {
                    LogLine(
                        "[Snapshot] Detected " + trackedEntries.Count +
                        " tracked change(s), " + unversionedEntries.Count +
                        " unversioned item(s).");
                }

                stagingFolder = Path.Combine(
                    projectFolder,
                    ".staging_" + Guid.NewGuid().ToString("N"));
                string stagingFiles = Path.Combine(stagingFolder, FilesDirectoryName);
                Directory.CreateDirectory(stagingFiles);

                string stagingPatch = Path.Combine(stagingFolder, PatchFileName);
                bool effectiveUnversionedOnly = unversionedOnly || degraded || !statusAvailable;
                bool hasTrackedChanges = !effectiveUnversionedOnly && trackedEntries.Count > 0;

                if (!effectiveUnversionedOnly && trackedEntries.Count > 0)
                {
                    LogLine("[Snapshot] Generating patch...");
                    try
                    {
                        await RunSvnDiffToFileAsync(root, stagingPatch, token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (!allowDegraded)
                            throw;

                        degraded = true;
                        effectiveUnversionedOnly = true;
                        hasTrackedChanges = false;
                        LogLine(
                            "<color=#FFAA00>[Snapshot] svn diff failed. Backing up changed files directly: " +
                            EscapeForTMP(ex.Message) + "</color>");
                    }
                }

                if (!File.Exists(stagingPatch))
                    File.WriteAllBytes(stagingPatch, Array.Empty<byte>());

                var copyItems = new Dictionary<string, CopyItem>(StringComparer.OrdinalIgnoreCase);
                var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var deletedPaths = new List<string>();

                if (statusAvailable)
                {
                    foreach (StatusEntry entry in unversionedEntries)
                    {
                        AddCopyItemFromStatus(
                            root,
                            projectFolder,
                            entry,
                            "Unversioned",
                            copyItems,
                            directories);
                    }

                    foreach (StatusEntry entry in trackedEntries)
                    {
                        if (entry.Item == "deleted")
                        {
                            deletedPaths.Add(entry.Path);
                            continue;
                        }

                        // Direct copies are kept for every tracked file, not
                        // only binaries. Patch restore is followed by these
                        // copies, so encoding/binary content stays exact.
                        AddCopyItemFromStatus(
                            root,
                            projectFolder,
                            entry,
                            "Tracked",
                            copyItems,
                            directories);
                    }
                }
                else
                {
                    LogLine(
                        "<color=#FFAA00>[Snapshot] Status unavailable. Backing up working tree files except .svn.</color>");
                    ExpandDirectoryForCopy(
                        root,
                        root,
                        projectFolder,
                        "Degraded",
                        copyItems,
                        directories);
                }

                deletedPaths = deletedPaths
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (existingManifest != null &&
                    existingManifest.HasTrackedChanges &&
                    !hasTrackedChanges &&
                    copyItems.Count == 0)
                {
                    LogLine(
                        "<color=yellow>[Snapshot] Warning: replacing a snapshot with tracked changes by an empty/clean snapshot.</color>");
                }

                var manifestFiles = new List<SnapshotFileEntry>();
                if (copyItems.Count > 0)
                {
                    long totalBytes = 0;
                    foreach (CopyItem item in copyItems.Values)
                    {
                        try { totalBytes += new FileInfo(item.SourcePath).Length; }
                        catch { }
                    }

                    string breakdown = string.Join(
                        ", ",
                        copyItems.Values
                            .GroupBy(i => i.Kind)
                            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(g => g.Key + ": " + g.Count()));

                    LogLine(
                        "[Snapshot] Backing up " + copyItems.Count + " file(s), " +
                        (totalBytes / 1024d / 1024d).ToString("0.0", CultureInfo.InvariantCulture) +
                        " MB (" + breakdown + ")...");
                }

                foreach (CopyItem item in copyItems.Values
                             .OrderBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();

                    string destination = ResolveInsideDirectory(stagingFiles, item.RelativePath);
                    CopyResult copy = await CopyAndHashAsync(
                            item.SourcePath,
                            destination,
                            token)
                        .ConfigureAwait(false);

                    manifestFiles.Add(new SnapshotFileEntry
                    {
                        RelativePath = item.RelativePath,
                        SizeBytes = copy.Length,
                        Sha256 = copy.Sha256,
                        Kind = item.Kind
                    });
                }

                foreach (string relativeDirectory in directories)
                {
                    Directory.CreateDirectory(
                        ResolveInsideDirectory(stagingFiles, relativeDirectory));
                }

                FileHashResult patchHash = await HashFileAsync(stagingPatch, token)
                    .ConfigureAwait(false);

                var manifest = new SnapshotManifest
                {
                    Version = 2,
                    CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    Reason = safeReason,
                    WorkingDir = workingDir,
                    WcRoot = root,
                    Url = info?.Url,
                    RepositoryRoot = info?.RepositoryRoot,
                    RepositoryUuid = info?.RepositoryUuid,
                    BaseRevision = info?.Revision,
                    UnversionedOnly = effectiveUnversionedOnly,
                    HasTrackedChanges = hasTrackedChanges,
                    Degraded = degraded,
                    Legacy = false,
                    PatchSizeBytes = patchHash.Length,
                    PatchSha256 = patchHash.Sha256,
                    TrackedChangeCount = trackedEntries.Count,
                    UnversionedCount = unversionedEntries.Count,
                    Files = manifestFiles,
                    DeletedPaths = deletedPaths,
                    Directories = directories
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    SwitchedPaths = switchedPaths
                };

                WriteManifestAndMeta(stagingFolder, manifest);
                // Hashes were computed while copying. For the fresh staging
                // folder only existence/size are rechecked; full SHA-256
                // verification still runs before restore.
                await VerifySnapshotFolderAsync(
                        stagingFolder,
                        manifest,
                        token,
                        verifyHashes: false)
                    .ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                SwapSnapshotFolder(projectFolder, stagingFolder);
                stagingFolder = null;

                LogLine(
                    "<color=#55FF55>[Snapshot] Successfully created (" +
                    EscapeForTMP(safeReason) + ") in " +
                    stopwatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) +
                    " s\nSaved to: " +
                    EscapeForTMP(projectFolder) + "</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Snapshot] Cancelled. Previous snapshot was kept.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine(
                    "<color=#FF9900>[Snapshot] FAILED. Previous snapshot was kept:\n" +
                    EscapeForTMP(ex.Message) + "</color>");
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(stagingFolder))
                    TryDeleteDirectory(stagingFolder);

                EndOperation(cts);
            }
        }

        private async Task<bool> RestoreSnapshotAsync()
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Snapshot] Another operation is already running.</color>");
                return false;
            }

            CancellationToken token = BeginOperation(out CancellationTokenSource cts);

            try
            {
                SVNManager manager = svnManager;
                string workingDir = manager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
                {
                    LogLine("<color=#FF9900>[Snapshot] Cannot verify project ownership. Load a project first.</color>");
                    return false;
                }

                workingDir = Path.GetFullPath(workingDir.Trim());
                string projectFolder = GetProjectFolder(workingDir);
                Directory.CreateDirectory(projectFolder);

                if (manager != null)
                    await manager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                if (!IsWorkingDirStillCurrent(workingDir))
                {
                    LogLine("<color=#FFAA00>[Snapshot] Project changed. Restore aborted.</color>");
                    return false;
                }

                EnsureSnapshotLayout(projectFolder);
                string snapshotFolder = Path.Combine(projectFolder, SnapshotName);
                string patchPath = Path.Combine(snapshotFolder, PatchFileName);
                string filesFolder = Path.Combine(snapshotFolder, FilesDirectoryName);
                string metaPath = Path.Combine(snapshotFolder, MetaFileName);
                string manifestPath = Path.Combine(snapshotFolder, ManifestFileName);

                if (!Directory.Exists(snapshotFolder) || !File.Exists(patchPath))
                {
                    LogLine(
                        "<color=#FFAA00>[Snapshot] No snapshot found to restore.\nExpected at: " +
                        EscapeForTMP(projectFolder) + "</color>");
                    return false;
                }

                if (!File.Exists(metaPath) || !File.Exists(manifestPath) ||
                    !Directory.Exists(filesFolder))
                {
                    LogLine(
                        "<color=#FF4444>[Snapshot] Snapshot is incomplete. Metadata/manifest/files folder is missing. Restore aborted.</color>");
                    return false;
                }

                Dictionary<string, string> meta = ReadMetadata(metaPath);
                SnapshotManifest manifest = TryReadManifest(manifestPath);
                if (manifest == null)
                {
                    LogLine("<color=#FF4444>[Snapshot] Snapshot manifest is corrupt. Restore aborted.</color>");
                    return false;
                }

                string snapshotWorkingDir = FirstNonEmpty(
                    manifest.WorkingDir,
                    GetMetaValue(meta, "WorkingDir"));
                if (string.IsNullOrWhiteSpace(snapshotWorkingDir) ||
                    !PathsEqual(snapshotWorkingDir, workingDir))
                {
                    LogLine(
                        "<color=#FF4444><b>[Snapshot] MISMATCH. This snapshot belongs to another project.</b></color>\n" +
                        "Snapshot: " + EscapeForTMP(snapshotWorkingDir) + "\n" +
                        "Current:  " + EscapeForTMP(workingDir));
                    return false;
                }

                SvnInfoData info = null;
                bool needsInfo =
                    !string.IsNullOrWhiteSpace(manifest.Url) ||
                    !string.IsNullOrWhiteSpace(manifest.RepositoryUuid) ||
                    !string.IsNullOrWhiteSpace(manifest.BaseRevision);

                try
                {
                    info = await GetSvnInfoAsync(workingDir, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (needsInfo)
                    {
                        LogLine(
                            "<color=#FF4444>[Snapshot] Could not verify repository/base revision. Restore aborted: " +
                            EscapeForTMP(ex.Message) + "</color>");
                        return false;
                    }

                    LogLine(
                        "<color=yellow>[Snapshot] Legacy/degraded snapshot. svn info unavailable: " +
                        EscapeForTMP(ex.Message) + "</color>");
                }

                if (info != null)
                {
                    if (!string.IsNullOrWhiteSpace(manifest.RepositoryUuid) &&
                        !string.Equals(
                            manifest.RepositoryUuid,
                            info.RepositoryUuid,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        LogLine("<color=#FF4444>[Snapshot] Repository UUID mismatch. Restore aborted.</color>");
                        return false;
                    }

                    if (!string.IsNullOrWhiteSpace(manifest.Url) &&
                        !UrlsEqual(manifest.Url, info.Url))
                    {
                        LogLine(
                            "<color=#FF4444>[Snapshot] Working copy URL mismatch. Restore aborted.</color>\n" +
                            "Snapshot: " + EscapeForTMP(manifest.Url) + "\n" +
                            "Current:  " + EscapeForTMP(info.Url));
                        return false;
                    }

                    if (!manifest.UnversionedOnly &&
                        !string.IsNullOrWhiteSpace(manifest.BaseRevision) &&
                        !string.Equals(manifest.BaseRevision, info.Revision, StringComparison.Ordinal))
                    {
                        LogLine(
                            "<color=#FF4444>[Snapshot] Base revision mismatch. Snapshot was created at r" +
                            EscapeForTMP(manifest.BaseRevision) +
                            ", current WC is r" + EscapeForTMP(info.Revision) +
                            ". Update/revert to the snapshot base revision first.</color>");
                        return false;
                    }
                }
                else if (manifest.Legacy || manifest.Degraded)
                {
                    LogLine(
                        "<color=yellow>[Snapshot] Restoring legacy/degraded snapshot without repository verification.</color>");
                }

                string root = FirstNonEmpty(info?.WcRoot, manifest.WcRoot, workingDir);
                root = Path.GetFullPath(root);

                await VerifySnapshotFolderAsync(snapshotFolder, manifest, token)
                    .ConfigureAwait(false);

                List<StatusEntry> statusEntries = new List<StatusEntry>();
                bool statusAvailable = false;
                try
                {
                    statusEntries = await GetStatusAsync(root, token).ConfigureAwait(false);
                    statusAvailable = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (!manifest.UnversionedOnly)
                    {
                        LogLine(
                            "<color=#FF4444>[Snapshot] Could not verify working copy status. Restore aborted: " +
                            EscapeForTMP(ex.Message) + "</color>");
                        return false;
                    }

                    LogLine(
                        "<color=yellow>[Snapshot] Status unavailable during unversioned-only restore: " +
                        EscapeForTMP(ex.Message) + "</color>");
                }

                List<StatusEntry> relevantEntries = ExcludeExternalDescendants(statusEntries);
                List<StatusEntry> blocking = relevantEntries.Where(IsBlockingStatus).ToList();
                if (blocking.Count > 0)
                {
                    LogLine(
                        "<color=#FF4444>[Snapshot] RESTORE BLOCKED. Resolve conflicted/missing/obstructed/locked items first:</color>\n" +
                        EscapeForTMP(string.Join("\n", blocking.Take(20).Select(e => e.Item + " " + e.Path))));
                    return false;
                }

                if (!manifest.UnversionedOnly)
                {
                    List<StatusEntry> versionedChanges = relevantEntries
                        .Where(IsTrackedChange)
                        .ToList();
                    if (versionedChanges.Count > 0)
                    {
                        LogLine(
                            "<color=#FF4444><b>[Snapshot] RESTORE BLOCKED</b></color>\n" +
                            "Your working copy has uncommitted VERSIONED changes:\n" +
                            EscapeForTMP(string.Join("\n", versionedChanges.Take(20).Select(e => e.Item + " " + e.Path))) +
                            "\n\n" +
                            "<b>What to do:</b>\n" +
                            "1. Keep current changes: use <b>Shelve</b> first, then restore snapshot.\n" +
                            "2. Discard current changes: use <b>Revert</b> first, then restore snapshot.");
                        return false;
                    }

                    List<string> currentSwitched = relevantEntries
                        .Where(e => e.Switched)
                        .Select(e => e.Path)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    List<string> snapshotSwitched = (manifest.SwitchedPaths ?? new List<string>())
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (!currentSwitched.SequenceEqual(snapshotSwitched, StringComparer.OrdinalIgnoreCase))
                    {
                        LogLine(
                            "<color=#FF4444>[Snapshot] Switched paths differ from snapshot. Restore aborted.</color>");
                        return false;
                    }
                }
                else if (statusAvailable)
                {
                    var trackedChangedPaths = new HashSet<string>(
                        relevantEntries.Where(IsTrackedChange).Select(e => e.Path),
                        StringComparer.OrdinalIgnoreCase);

                    List<string> overlaps = (manifest.Files ?? new List<SnapshotFileEntry>())
                        .Select(f => f.RelativePath)
                        .Where(p => trackedChangedPaths.Contains(p))
                        .Take(20)
                        .ToList();

                    if (overlaps.Count > 0)
                    {
                        LogLine(
                            "<color=#FF4444>[Snapshot] RESTORE BLOCKED. Unversioned-only snapshot would overwrite tracked changed files:</color>\n" +
                            EscapeForTMP(string.Join("\n", overlaps)));
                        return false;
                    }
                }

                ValidateRestoreDestinations(root, manifest);

                string safetyBackupFolder = await CreatePreRestoreSafetyBackupAsync(
                        projectFolder,
                        root,
                        manifest,
                        token)
                    .ConfigureAwait(false);

                if (!string.IsNullOrEmpty(safetyBackupFolder))
                {
                    LogLine(
                        "[Snapshot] Pre-restore safety backup: " +
                        EscapeForTMP(safetyBackupFolder));
                }

                if (!manifest.UnversionedOnly && manifest.PatchSizeBytes > 0 &&
                    !string.IsNullOrEmpty(safetyBackupFolder))
                {
                    int removedObstructions = RemoveUnversionedObstructionsBeforePatch(
                        root, manifest, relevantEntries);
                    if (removedObstructions > 0)
                    {
                        LogLine(
                            "[Snapshot] Removed " + removedObstructions +
                            " unversioned item(s) obstructing the patch " +
                            "(copied to pre-restore backup first). " +
                            "Patch will recreate them.");
                    }
                }

                HashSet<string> rejectFilesBefore = new HashSet<string>(
                    relevantEntries
                        .Where(e => e.Item == "unversioned" &&
                                    e.Path.EndsWith(".rej", StringComparison.OrdinalIgnoreCase))
                        .Select(e => e.Path),
                    StringComparer.OrdinalIgnoreCase);

                if (!manifest.UnversionedOnly && manifest.PatchSizeBytes > 0)
                {
                    LogLine("<color=green>[Snapshot] Working copy is clean. Applying patch...</color>");

                    string output = await SvnRunner.RunAsync(
                            "patch " + QuoteSvnArg(patchPath) + " " + QuoteSvnArg(root),
                            root,
                            true,
                            token)
                        .ConfigureAwait(false);

                    if (PatchOutputIndicatesFailure(output))
                    {
                        LogLine(
                            "<color=#FFAA00>[Snapshot] SVN patch reported conflicts/skipped files. " +
                            "Working copy may be partially patched. Inspect status.</color>\n" +
                            EscapeForTMP(Truncate(output, 1000)));
                        return false;
                    }

                    List<StatusEntry> afterPatch = ExcludeExternalDescendants(
                        await GetStatusAsync(root, token).ConfigureAwait(false));

                    List<StatusEntry> afterBlocking = afterPatch
                        .Where(IsBlockingStatus)
                        .ToList();
                    List<string> newRejects = afterPatch
                        .Where(e => e.Item == "unversioned" &&
                                    e.Path.EndsWith(".rej", StringComparison.OrdinalIgnoreCase) &&
                                    !rejectFilesBefore.Contains(e.Path))
                        .Select(e => e.Path)
                        .ToList();

                    if (afterBlocking.Count > 0 || newRejects.Count > 0)
                    {
                        LogLine(
                            "<color=#FFAA00>[Snapshot] Patch left conflicts/reject files. Restore stopped before file overlay.</color>\n" +
                            EscapeForTMP(string.Join(
                                "\n",
                                afterBlocking.Select(e => e.Item + " " + e.Path).Concat(newRejects))));
                        return false;
                    }

                    LogLine("<color=green>[Snapshot] Patch applied successfully.</color>");
                }

                foreach (string relativeDirectory in manifest.Directories ?? new List<string>())
                {
                    token.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(ResolveInsideDirectory(root, relativeDirectory));
                }

                foreach (SnapshotFileEntry file in manifest.Files ?? new List<SnapshotFileEntry>())
                {
                    token.ThrowIfCancellationRequested();
                    string source = ResolveInsideDirectory(filesFolder, file.RelativePath);
                    string destination = ResolveInsideDirectory(root, file.RelativePath);

                    await CopyFileAtomicAsync(
                            source,
                            destination,
                            file.SizeBytes,
                            file.Sha256,
                            token)
                        .ConfigureAwait(false);
                }

                foreach (string deletedPath in manifest.DeletedPaths ?? new List<string>())
                {
                    token.ThrowIfCancellationRequested();
                    string destination = ResolveInsideDirectory(root, deletedPath);
                    DeleteFileOrDirectory(destination);
                }

                if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                {
                    LogLine("[Snapshot] Refreshing workspace...");
                    await RefreshWorkspaceAsync(manager, token).ConfigureAwait(false);
                }

                LogLine(
                    "<color=#55FF55>[Snapshot] Restore completed successfully (from: " +
                    EscapeForTMP(projectFolder) + ").</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Snapshot] Restore cancelled.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine(
                    "<color=#FFAA00>[Snapshot] Restore failed: " +
                    EscapeForTMP(ex.Message) + "</color>");
                return false;
            }
            finally
            {
                EndOperation(cts);
            }
        }

        private async Task<bool> DeleteSnapshotAsync()
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Snapshot] Cannot delete. Another snapshot operation is running.</color>");
                return false;
            }

            CancellationToken token = BeginOperation(out CancellationTokenSource cts);

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogLine("<color=#FFAA00>[Snapshot] Cannot delete. Load a project first.</color>");
                    return false;
                }

                string projectFolder = GetProjectFolder(workingDir);
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    EnsureSnapshotLayout(projectFolder);

                    DeleteDirectorySafe(Path.Combine(projectFolder, SnapshotName));
                    TryDeleteFile(Path.Combine(projectFolder, PatchFileName));
                    DeleteDirectorySafe(Path.Combine(projectFolder, FilesDirectoryName));
                    TryDeleteFile(Path.Combine(projectFolder, MetaFileName));
                    TryDeleteFile(Path.Combine(projectFolder, ManifestFileName));

                    if (Directory.Exists(projectFolder))
                    {
                        foreach (string dir in Directory.GetDirectories(projectFolder))
                        {
                            string name = Path.GetFileName(dir);
                            if (name.StartsWith(".staging_", StringComparison.Ordinal) ||
                                name.StartsWith(".previous_", StringComparison.Ordinal) ||
                                name.StartsWith(".legacy_staging_", StringComparison.Ordinal))
                            {
                                DeleteDirectorySafe(dir);
                            }
                        }
                    }
                }, token).ConfigureAwait(false);

                LogLine(
                    "<color=yellow>[Snapshot] Snapshot deleted.\nPath: " +
                    EscapeForTMP(projectFolder) + "</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Snapshot] Delete cancelled.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine(
                    "<color=#FFAA00>[Snapshot] Delete failed:</color> " +
                    EscapeForTMP(ex.Message));
                return false;
            }
            finally
            {
                EndOperation(cts);
            }
        }

        public SnapshotInfo GetCurrentSnapshotInfo()
        {
            string workingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir))
                return null;

            string projectFolder = GetProjectFolder(workingDir);
            if (!Directory.Exists(projectFolder))
                return null;

            EnsureSnapshotLayout(projectFolder);

            string snapshotFolder = Path.Combine(projectFolder, SnapshotName);
            string patchPath = Path.Combine(snapshotFolder, PatchFileName);
            string metaPath = Path.Combine(snapshotFolder, MetaFileName);
            string manifestPath = Path.Combine(snapshotFolder, ManifestFileName);
            string filesFolder = Path.Combine(snapshotFolder, FilesDirectoryName);

            if (!Directory.Exists(snapshotFolder) || !File.Exists(patchPath))
                return null;

            SnapshotManifest manifest = TryReadManifest(manifestPath);
            Dictionary<string, string> meta = File.Exists(metaPath)
                ? ReadMetadata(metaPath)
                : new Dictionary<string, string>();

            var info = new SnapshotInfo
            {
                Exists = true,
                FolderPath = projectFolder,
                Date = File.GetLastWriteTime(patchPath),
                SizeBytes = new FileInfo(patchPath).Length,
                IsComplete =
                    manifest != null &&
                    File.Exists(metaPath) &&
                    Directory.Exists(filesFolder),
                IsLegacy = manifest?.Legacy ?? false,
                IsDegraded = manifest?.Degraded ?? false,
                Url = manifest?.Url,
                RepositoryUuid = manifest?.RepositoryUuid,
                BaseRevision = manifest?.BaseRevision
            };

            if (manifest != null)
            {
                info.Reason = manifest.Reason;
                info.HasTrackedChanges = manifest.HasTrackedChanges;
                info.IsUnversionedOnly = manifest.UnversionedOnly;
                info.TrackedFileCount = manifest.TrackedChangeCount;
                info.UnversionedFileCount = manifest.UnversionedCount;
                info.SizeBytes = manifest.PatchSizeBytes +
                                 (manifest.Files?.Sum(f => Math.Max(0, f.SizeBytes)) ?? 0);

                if (DateTime.TryParse(
                        manifest.CreatedUtc,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal,
                        out DateTime createdUtc))
                {
                    info.Date = createdUtc.ToLocalTime();
                }
            }
            else
            {
                info.Reason = GetMetaValue(meta, "Reason");
                info.HasTrackedChanges = GetMetaValue(meta, "Tracked") == "1";
                info.IsUnversionedOnly = GetMetaValue(meta, "UnversionedOnly") == "1";
            }

            return info;
        }

        public Task<SnapshotInfo> GetCurrentSnapshotInfoAsync()
        {
            return Task.Run(() => GetCurrentSnapshotInfo());
        }

        private async Task RefreshWorkspaceAsync(SVNManager manager, CancellationToken token)
        {
#if UNITY_EDITOR
            try
            {
                var refreshTcs = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using (token.Register(() => refreshTcs.TrySetCanceled(token)))
                {
                    PostUI(() =>
                    {
                        try
                        {
                            UnityEditor.AssetDatabase.Refresh();
                            refreshTcs.TrySetResult(true);
                        }
                        catch (Exception ex)
                        {
                            refreshTcs.TrySetException(ex);
                        }
                    });

                    await refreshTcs.Task.ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                LogLine(
                    "<color=yellow>[Snapshot] Files restored, but AssetDatabase refresh was cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogLine(
                    "<color=yellow>[Snapshot] Files restored, but AssetDatabase refresh failed: " +
                    EscapeForTMP(ex.Message) + "</color>");
            }
#endif

            if (manager != null && Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    await manager.RefreshStatus().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogLine(
                        "<color=yellow>[Snapshot] Files restored, but status refresh failed: " +
                        EscapeForTMP(ex.Message) + "</color>");
                }
            }
        }

        private bool IsWorkingDirStillCurrent(string workingDir)
        {
            string current = svnManager?.WorkingDir;
            return !string.IsNullOrWhiteSpace(current) &&
                   PathsEqual(current, workingDir);
        }

        private static async Task<SvnInfoData> GetSvnInfoAsync(
            string workingDir,
            CancellationToken token)
        {
            string xml = await SvnRunner.RunAsync(
                    "info --xml " + QuoteSvnArg(workingDir),
                    workingDir,
                    true,
                    token)
                .ConfigureAwait(false);

            XmlDocument doc = LoadXmlSecure(xml);
            XmlNode entry = doc.SelectSingleNode("//entry");
            if (entry == null)
                throw new InvalidDataException("svn info returned no entry.");

            return new SvnInfoData
            {
                Revision = entry.Attributes?["revision"]?.Value?.Trim(),
                Url = entry.SelectSingleNode("url")?.InnerText?.Trim(),
                RepositoryRoot = entry.SelectSingleNode("repository/root")?.InnerText?.Trim(),
                RepositoryUuid = entry.SelectSingleNode("repository/uuid")?.InnerText?.Trim(),
                WcRoot = entry.SelectSingleNode("wc-info/wcroot-abspath")?.InnerText?.Trim()
            };
        }

        private static async Task<List<StatusEntry>> GetStatusAsync(
            string root,
            CancellationToken token)
        {
            string xml = await SvnRunner.RunAsync(
                    "status --xml",
                    root,
                    true,
                    token)
                .ConfigureAwait(false);

            var result = new List<StatusEntry>();
            if (string.IsNullOrWhiteSpace(xml))
                return result;

            XmlDocument doc = LoadXmlSecure(xml);
            XmlNodeList entries = doc.SelectNodes("//entry");
            if (entries == null)
                return result;

            foreach (XmlNode node in entries)
            {
                string path = node.Attributes?["path"]?.Value ?? string.Empty;
                XmlNode wcStatus = node.SelectSingleNode("wc-status");
                if (wcStatus == null)
                    continue;

                result.Add(new StatusEntry
                {
                    Path = NormalizeStatusPath(root, path),
                    Item = (wcStatus.Attributes?["item"]?.Value ?? string.Empty).Trim(),
                    Props = (wcStatus.Attributes?["props"]?.Value ?? string.Empty).Trim(),
                    TreeConflicted = IsTrue(wcStatus.Attributes?["tree-conflicted"]?.Value),
                    Copied = IsTrue(wcStatus.Attributes?["copied"]?.Value),
                    Switched = IsTrue(wcStatus.Attributes?["switched"]?.Value),
                    WcLocked = IsTrue(wcStatus.Attributes?["wc-locked"]?.Value)
                });
            }

            return result
                .Where(e => !string.IsNullOrWhiteSpace(e.Path))
                .ToList();
        }

        private static string NormalizeStatusPath(string root, string path)
        {
            string normalized = (path ?? string.Empty).Trim().Replace('\\', '/');
            if (Path.IsPathRooted(path))
            {
                string rootNorm = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/');
                string pathNorm = Path.GetFullPath(path).Replace('\\', '/');
                if (pathNorm.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
                    normalized = pathNorm.Substring(rootNorm.Length + 1);
            }

            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized.Substring(2);

            return normalized.Trim('/');
        }

        private static List<StatusEntry> ExcludeExternalDescendants(List<StatusEntry> entries)
        {
            List<string> externalRoots = entries
                .Where(e => e.Item == "external")
                .Select(e => e.Path)
                .ToList();

            return entries
                .Where(entry =>
                    entry.Item == "external" ||
                    !externalRoots.Any(external =>
                        entry.Path.StartsWith(external + "/", StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        private static bool IsBlockingStatus(StatusEntry entry)
        {
            return entry.TreeConflicted ||
                   entry.WcLocked ||
                   entry.Item == "conflicted" ||
                   entry.Item == "obstructed" ||
                   entry.Item == "incomplete" ||
                   entry.Item == "missing" ||
                   entry.Props == "conflicted";
        }

        private static bool IsTrackedChange(StatusEntry entry)
        {
            return entry.Item == "modified" ||
                   entry.Item == "added" ||
                   entry.Item == "deleted" ||
                   entry.Item == "replaced" ||
                   entry.Item == "merged" ||
                   entry.Props == "modified";
        }

        private async Task RunSvnDiffToFileAsync(
            string root,
            string patchPath,
            CancellationToken token)
        {
            string patchDir = Path.GetDirectoryName(patchPath);
            if (!string.IsNullOrEmpty(patchDir))
                Directory.CreateDirectory(patchDir);

            bool processStarted = false;

            try
            {
                string svnExecutable =
                    Environment.OSVersion.Platform == PlatformID.Win32NT
                        ? "svn.exe"
                        : "svn";

                var startInfo = new ProcessStartInfo
                {
                    FileName = svnExecutable,
                    Arguments = "diff",
                    WorkingDirectory = root,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using (var process = new Process { StartInfo = startInfo })
                using (token.Register(() =>
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill();
                    }
                    catch { }
                }))
                {
                    process.Start();
                    processStarted = true;

                    Task<string> stderrTask = process.StandardError.ReadToEndAsync();

                    using (var patchStream = new FileStream(
                               patchPath,
                               FileMode.Create,
                               FileAccess.Write,
                               FileShare.None,
                               81920,
                               useAsync: true))
                    {
                        await process.StandardOutput.BaseStream
                            .CopyToAsync(patchStream, 81920, token)
                            .ConfigureAwait(false);
                        await patchStream.FlushAsync(token).ConfigureAwait(false);
                    }

                    while (!process.HasExited)
                    {
                        token.ThrowIfCancellationRequested();
                        await Task.Delay(25, token).ConfigureAwait(false);
                    }

                    string stderr = await stderrTask.ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    if (process.ExitCode != 0)
                    {
                        throw new IOException(
                            "svn diff failed with exit code " + process.ExitCode +
                            (string.IsNullOrWhiteSpace(stderr) ? "." : ": " + stderr.Trim()));
                    }
                }
            }
            catch (Exception ex) when (
                !processStarted &&
                (ex is Win32Exception || ex is FileNotFoundException))
            {
                LogLine(
                    "<color=yellow>[Snapshot] svn executable not found in PATH. " +
                    "Falling back to text diff through SvnRunner; binary/encoding fidelity is not guaranteed.</color>");

                string diff = await SvnRunner.RunAsync(
                        "diff",
                        root,
                        true,
                        token)
                    .ConfigureAwait(false);

                await File.WriteAllBytesAsync(
                        patchPath,
                        new UTF8Encoding(false).GetBytes(diff ?? string.Empty),
                        token)
                    .ConfigureAwait(false);
            }
        }

        private void AddCopyItemFromStatus(
            string root,
            string projectFolder,
            StatusEntry entry,
            string kind,
            Dictionary<string, CopyItem> copyItems,
            HashSet<string> directories)
        {
            // svn status reports the WC root itself as ".".
            string sourcePath = entry.Path == "."
                ? root
                : ResolveInsideDirectory(root, entry.Path);

            if (Directory.Exists(sourcePath))
            {
                if (entry.Path != ".")
                    directories.Add(entry.Path);

                // A tracked directory must not be expanded blindly. For a
                // normal added/modified directory, svn status already lists
                // the changed children individually; expanding it would copy
                // the whole subtree, including unchanged files. The exception
                // is a copied/moved directory: its children are only
                // indirectly scheduled for addition and may not appear in
                // status, so the subtree has to be backed up directly.
                // Unversioned directories are expanded because status lists
                // only the top directory, not its contents.
                bool expandDirectory = kind != "Tracked" || entry.Copied;
                if (!expandDirectory)
                    return;

                int countBefore = copyItems.Count;
                ExpandDirectoryForCopy(
                    root,
                    sourcePath,
                    projectFolder,
                    kind,
                    copyItems,
                    directories);

                int expandedCount = copyItems.Count - countBefore;
                if (expandedCount > 20)
                {
                    LogLine(
                        "[Snapshot] Directory '" + EscapeForTMP(entry.Path) +
                        "' expanded to " + expandedCount + " file(s) (kind=" + kind +
                        ", item=" + EscapeForTMP(entry.Item) +
                        ", copied=" + entry.Copied + ").");
                }
                return;
            }

            if (!File.Exists(sourcePath))
            {
                if (entry.Item != "deleted")
                {
                    throw new FileNotFoundException(
                        "Changed file disappeared during snapshot: " + entry.Path,
                        sourcePath);
                }
                return;
            }

            AddCopyFile(root, projectFolder, sourcePath, entry.Path, kind, copyItems);
        }

        private void ExpandDirectoryForCopy(
            string root,
            string sourceDirectory,
            string projectFolder,
            string kind,
            Dictionary<string, CopyItem> copyItems,
            HashSet<string> directories)
        {
            var stack = new Stack<string>();
            stack.Push(sourceDirectory);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                ThrowIfReparsePoint(current);

                foreach (string dir in Directory.GetDirectories(current))
                {
                    string name = Path.GetFileName(dir);
                    if (string.Equals(name, ".svn", StringComparison.OrdinalIgnoreCase))
                    {
                        LogLine(
                            "<color=yellow>[Snapshot] Skipping nested .svn directory: " +
                            EscapeForTMP(dir) + "</color>");
                        continue;
                    }

                    ThrowIfReparsePoint(dir);
                    string relative = GetRelativePath(root, dir);
                    if (!string.IsNullOrEmpty(relative))
                        directories.Add(relative);
                    stack.Push(dir);
                }

                foreach (string file in Directory.GetFiles(current))
                {
                    string relative = GetRelativePath(root, file);
                    if (string.IsNullOrEmpty(relative))
                        continue;

                    AddCopyFile(root, projectFolder, file, relative, kind, copyItems);
                }
            }
        }

        private void AddCopyFile(
            string root,
            string projectFolder,
            string sourcePath,
            string relativePath,
            string kind,
            Dictionary<string, CopyItem> copyItems)
        {
            string normalizedRelative = NormalizeRelativePath(relativePath);
            if (string.IsNullOrEmpty(normalizedRelative))
                return;

            if (normalizedRelative.IndexOf(".restore_tmp_", StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalizedRelative.IndexOf(".snapshot_tmp_", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                LogLine(
                    "<color=yellow>[Snapshot] Skipping restore temp file: " +
                    EscapeForTMP(normalizedRelative) + "</color>");
                return;
            }

            string fullSource = Path.GetFullPath(sourcePath);
            if (IsPathInsideDirectory(fullSource, projectFolder))
                return;

            ThrowIfReparsePoint(fullSource);

            if (copyItems.TryGetValue(normalizedRelative, out CopyItem existing))
            {
                if (existing.Kind != "Tracked" && kind == "Tracked")
                    existing.Kind = kind;
                return;
            }

            copyItems[normalizedRelative] = new CopyItem
            {
                RelativePath = normalizedRelative,
                SourcePath = fullSource,
                Kind = kind
            };
        }

        private static void ThrowIfReparsePoint(string path)
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException(
                    "Snapshot does not follow links/junctions. Remove or version this path first: " +
                    path);
            }
        }

        private void EnsureSnapshotLayout(string projectFolder)
        {
            Directory.CreateDirectory(projectFolder);
            string snapshotFolder = Path.Combine(projectFolder, SnapshotName);

            if (!Directory.Exists(snapshotFolder))
            {
                string previous = Directory.GetDirectories(projectFolder, ".previous_*")
                    .OrderByDescending(Directory.GetLastWriteTimeUtc)
                    .FirstOrDefault(dir =>
                        File.Exists(Path.Combine(dir, PatchFileName)) &&
                        File.Exists(Path.Combine(dir, ManifestFileName)));

                if (!string.IsNullOrEmpty(previous))
                    Directory.Move(previous, snapshotFolder);
            }

            if (Directory.Exists(snapshotFolder))
                return;

            string legacyPatch = Path.Combine(projectFolder, PatchFileName);
            if (!File.Exists(legacyPatch))
                return;

            string staging = Path.Combine(
                projectFolder,
                ".legacy_staging_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);

            try
            {
                File.Move(legacyPatch, Path.Combine(staging, PatchFileName));

                string legacyFiles = Path.Combine(projectFolder, FilesDirectoryName);
                string stagingFiles = Path.Combine(staging, FilesDirectoryName);
                if (Directory.Exists(legacyFiles))
                    Directory.Move(legacyFiles, stagingFiles);
                else
                    Directory.CreateDirectory(stagingFiles);

                string legacyMeta = Path.Combine(projectFolder, MetaFileName);
                string stagingMeta = Path.Combine(staging, MetaFileName);
                if (File.Exists(legacyMeta))
                    File.Move(legacyMeta, stagingMeta);

                Dictionary<string, string> meta = File.Exists(stagingMeta)
                    ? ReadMetadata(stagingMeta)
                    : new Dictionary<string, string>();

                var files = new List<SnapshotFileEntry>();
                foreach (string file in Directory.GetFiles(
                             stagingFiles,
                             "*",
                             SearchOption.AllDirectories))
                {
                    files.Add(new SnapshotFileEntry
                    {
                        RelativePath = GetRelativePath(stagingFiles, file),
                        SizeBytes = new FileInfo(file).Length,
                        Sha256 = string.Empty,
                        Kind = "Legacy"
                    });
                }

                string patch = Path.Combine(staging, PatchFileName);
                var manifest = new SnapshotManifest
                {
                    Version = 2,
                    CreatedUtc = File.GetLastWriteTimeUtc(patch)
                        .ToString("o", CultureInfo.InvariantCulture),
                    Reason = GetMetaValue(meta, "Reason") ?? "Legacy",
                    WorkingDir = GetMetaValue(meta, "WorkingDir"),
                    WcRoot = GetMetaValue(meta, "WorkingDir"),
                    UnversionedOnly = GetMetaValue(meta, "UnversionedOnly") == "1",
                    HasTrackedChanges = GetMetaValue(meta, "Tracked") == "1",
                    Legacy = true,
                    PatchSizeBytes = new FileInfo(patch).Length,
                    PatchSha256 = string.Empty,
                    TrackedChangeCount = CountPatchIndexLines(patch),
                    UnversionedCount = ParseInt(GetMetaValue(meta, "Unversioned")),
                    Files = files,
                    DeletedPaths = new List<string>(),
                    Directories = new List<string>(),
                    SwitchedPaths = new List<string>()
                };

                WriteManifestAndMeta(staging, manifest);
                Directory.Move(staging, snapshotFolder);
            }
            catch
            {
                TryRollbackLegacyMigration(projectFolder, staging);
                throw;
            }
        }

        private static void TryRollbackLegacyMigration(string projectFolder, string staging)
        {
            try
            {
                string stagingPatch = Path.Combine(staging, PatchFileName);
                string legacyPatch = Path.Combine(projectFolder, PatchFileName);
                if (File.Exists(stagingPatch) && !File.Exists(legacyPatch))
                    File.Move(stagingPatch, legacyPatch);

                string stagingFiles = Path.Combine(staging, FilesDirectoryName);
                string legacyFiles = Path.Combine(projectFolder, FilesDirectoryName);
                if (Directory.Exists(stagingFiles) && !Directory.Exists(legacyFiles))
                    Directory.Move(stagingFiles, legacyFiles);

                string stagingMeta = Path.Combine(staging, MetaFileName);
                string legacyMeta = Path.Combine(projectFolder, MetaFileName);
                if (File.Exists(stagingMeta) && !File.Exists(legacyMeta))
                    File.Move(stagingMeta, legacyMeta);

                TryDeleteDirectory(staging);
            }
            catch
            {
            }
        }

        private static void SwapSnapshotFolder(string projectFolder, string stagingFolder)
        {
            string snapshotFolder = Path.Combine(projectFolder, SnapshotName);
            string previousFolder = Path.Combine(
                projectFolder,
                ".previous_" + Guid.NewGuid().ToString("N"));

            bool movedCurrentToPrevious = false;

            try
            {
                if (Directory.Exists(snapshotFolder))
                {
                    Directory.Move(snapshotFolder, previousFolder);
                    movedCurrentToPrevious = true;
                }

                Directory.Move(stagingFolder, snapshotFolder);
            }
            catch
            {
                if (movedCurrentToPrevious &&
                    !Directory.Exists(snapshotFolder) &&
                    Directory.Exists(previousFolder))
                {
                    Directory.Move(previousFolder, snapshotFolder);
                }
                throw;
            }

            if (movedCurrentToPrevious)
                TryDeleteDirectory(previousFolder);
        }

        private static void WriteManifestAndMeta(
            string snapshotFolder,
            SnapshotManifest manifest)
        {
            Directory.CreateDirectory(snapshotFolder);
            Directory.CreateDirectory(Path.Combine(snapshotFolder, FilesDirectoryName));

            string manifestJson = JsonUtility.ToJson(manifest, true);
            WriteAndFlush(
                Path.Combine(snapshotFolder, ManifestFileName),
                new UTF8Encoding(false).GetBytes(manifestJson));

            var sb = new StringBuilder();
            sb.AppendLine("Version=" + manifest.Version);
            sb.AppendLine("Reason=" + SanitizeSingleLine(manifest.Reason, "Manual"));
            sb.AppendLine("Date=" + DateTime.Now.ToString(
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture));
            sb.AppendLine("CreatedUtc=" + (manifest.CreatedUtc ?? string.Empty));
            sb.AppendLine("WorkingDir=" + (manifest.WorkingDir ?? string.Empty));
            sb.AppendLine("WcRoot=" + (manifest.WcRoot ?? string.Empty));
            sb.AppendLine("Url=" + (manifest.Url ?? string.Empty));
            sb.AppendLine("RepositoryRoot=" + (manifest.RepositoryRoot ?? string.Empty));
            sb.AppendLine("RepositoryUuid=" + (manifest.RepositoryUuid ?? string.Empty));
            sb.AppendLine("BaseRevision=" + (manifest.BaseRevision ?? string.Empty));
            sb.AppendLine("Tracked=" + (manifest.HasTrackedChanges ? "1" : "0"));
            sb.AppendLine("Unversioned=" + manifest.UnversionedCount);
            sb.AppendLine("UnversionedOnly=" + (manifest.UnversionedOnly ? "1" : "0"));
            sb.AppendLine("Degraded=" + (manifest.Degraded ? "1" : "0"));
            sb.AppendLine("Legacy=" + (manifest.Legacy ? "1" : "0"));

            WriteAndFlush(
                Path.Combine(snapshotFolder, MetaFileName),
                new UTF8Encoding(false).GetBytes(sb.ToString()));
        }

        private static SnapshotManifest TryReadManifest(string manifestPath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(manifestPath) || !File.Exists(manifestPath))
                    return null;

                var info = new FileInfo(manifestPath);
                if (info.Length <= 0 || info.Length > MaxManifestBytes)
                    return null;

                string json = File.ReadAllText(manifestPath, Encoding.UTF8);
                SnapshotManifest manifest = JsonUtility.FromJson<SnapshotManifest>(json);
                if (manifest == null)
                    return null;

                manifest.Files = manifest.Files ?? new List<SnapshotFileEntry>();
                manifest.DeletedPaths = manifest.DeletedPaths ?? new List<string>();
                manifest.Directories = manifest.Directories ?? new List<string>();
                manifest.SwitchedPaths = manifest.SwitchedPaths ?? new List<string>();
                return manifest;
            }
            catch
            {
                return null;
            }
        }

        private static async Task VerifySnapshotFolderAsync(
            string snapshotFolder,
            SnapshotManifest manifest,
            CancellationToken token,
            bool verifyHashes = true)
        {
            string patchPath = Path.Combine(snapshotFolder, PatchFileName);
            string filesFolder = Path.Combine(snapshotFolder, FilesDirectoryName);

            if (!File.Exists(patchPath))
                throw new FileNotFoundException("Snapshot patch is missing.", patchPath);
            if (!Directory.Exists(filesFolder))
                throw new DirectoryNotFoundException("Snapshot files folder is missing: " + filesFolder);

            if (manifest.PatchSizeBytes >= 0 &&
                new FileInfo(patchPath).Length != manifest.PatchSizeBytes)
            {
                throw new InvalidDataException("Snapshot patch size mismatch.");
            }

            if (verifyHashes && !string.IsNullOrWhiteSpace(manifest.PatchSha256))
            {
                FileHashResult patch = await HashFileAsync(patchPath, token).ConfigureAwait(false);
                if (!string.Equals(patch.Sha256, manifest.PatchSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Snapshot patch SHA-256 mismatch.");
            }

            foreach (SnapshotFileEntry file in manifest.Files ?? new List<SnapshotFileEntry>())
            {
                token.ThrowIfCancellationRequested();
                string path = ResolveInsideDirectory(filesFolder, file.RelativePath);
                if (!File.Exists(path))
                    throw new FileNotFoundException("Snapshot file is missing: " + file.RelativePath, path);

                if (file.SizeBytes >= 0 && new FileInfo(path).Length != file.SizeBytes)
                    throw new InvalidDataException("Snapshot file size mismatch: " + file.RelativePath);

                if (verifyHashes && !string.IsNullOrWhiteSpace(file.Sha256))
                {
                    FileHashResult hash = await HashFileAsync(path, token).ConfigureAwait(false);
                    if (!string.Equals(hash.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Snapshot file SHA-256 mismatch: " + file.RelativePath);
                }
            }
        }

        private static void ValidateRestoreDestinations(
            string root,
            SnapshotManifest manifest)
        {
            foreach (SnapshotFileEntry file in manifest.Files ?? new List<SnapshotFileEntry>())
            {
                string destination = ResolveInsideDirectory(root, file.RelativePath);
                if (Directory.Exists(destination))
                {
                    throw new IOException(
                        "Restore destination is a directory, snapshot contains a file: " +
                        file.RelativePath);
                }
            }

            foreach (string relativeDirectory in manifest.Directories ?? new List<string>())
            {
                string destination = ResolveInsideDirectory(root, relativeDirectory);
                if (File.Exists(destination))
                {
                    throw new IOException(
                        "Restore destination is a file, snapshot contains a directory: " +
                        relativeDirectory);
                }
            }
        }

        // Pliki Added po Revert zostaja na dysku jako unversioned (?).
        // svn patch nie utworzy ich wtedy ponownie: "obstructed by
        // unversioned node". Safety backup juz skopiowal ich zawartosc,
        // wiec usuwamy tylko te, ktore sa w manifiescie snapshotu i
        // ktore patch ma odtworzyc. Overlay po patchu przywraca je
        // z kopii w snapshocie, ze statusem A.
        private static int RemoveUnversionedObstructionsBeforePatch(
            string root,
            SnapshotManifest manifest,
            List<StatusEntry> statusEntries)
        {
            var unversionedPaths = new HashSet<string>(
                (statusEntries ?? new List<StatusEntry>())
                    .Where(e => e.Item == "unversioned")
                    .Select(e => NormalizeRelativePath(e.Path))
                    .Where(p => p.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            if (unversionedPaths.Count == 0)
                return 0;

            Func<string, bool> isObstructed = relativePath =>
            {
                string normalized = NormalizeRelativePath(relativePath);
                if (normalized.Length == 0)
                    return false;
                if (unversionedPaths.Contains(normalized))
                    return true;
                foreach (string unversioned in unversionedPaths)
                {
                    if (normalized.StartsWith(
                            unversioned + "/",
                            StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            };

            int removed = 0;

            foreach (SnapshotFileEntry file in manifest.Files ?? new List<SnapshotFileEntry>())
            {
                if (!isObstructed(file.RelativePath))
                    continue;

                string destination = ResolveInsideDirectory(root, file.RelativePath);
                if (File.Exists(destination))
                {
                    ClearReadOnlyIfNeeded(destination);
                    File.Delete(destination);
                    removed++;
                }
            }

            foreach (string relativeDirectory in (manifest.Directories ?? new List<string>())
                         .Where(isObstructed)
                         .OrderByDescending(p => p.Count(c => c == '/')))
            {
                string destination = ResolveInsideDirectory(root, relativeDirectory);
                if (Directory.Exists(destination) &&
                    !Directory.EnumerateFileSystemEntries(destination).Any())
                {
                    Directory.Delete(destination, false);
                    removed++;
                }
            }

            return removed;
        }

        private async Task<string> CreatePreRestoreSafetyBackupAsync(
            string projectFolder,
            string root,
            SnapshotManifest manifest,
            CancellationToken token)
        {
            var pathsToBackup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (SnapshotFileEntry file in manifest.Files ?? new List<SnapshotFileEntry>())
            {
                string destination = ResolveInsideDirectory(root, file.RelativePath);
                if (File.Exists(destination) || Directory.Exists(destination))
                    pathsToBackup.Add(file.RelativePath);
            }

            foreach (string deletedPath in manifest.DeletedPaths ?? new List<string>())
            {
                string destination = ResolveInsideDirectory(root, deletedPath);
                if (File.Exists(destination) || Directory.Exists(destination))
                    pathsToBackup.Add(deletedPath);
            }

            if (pathsToBackup.Count == 0)
                return null;

            string backupFolder = Path.Combine(
                projectFolder,
                "PreRestoreBackup_" +
                DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) +
                "_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string backupFiles = Path.Combine(backupFolder, "Files");
            Directory.CreateDirectory(backupFiles);

            var backupEntries = new List<SnapshotFileEntry>();
            var backedUpPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string relativePath in pathsToBackup
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                string source = ResolveInsideDirectory(root, relativePath);

                if (File.Exists(source))
                {
                    if (!backedUpPaths.Add(relativePath.Replace('\\', '/')))
                        continue;

                    string destination = ResolveInsideDirectory(backupFiles, relativePath);
                    CopyResult copy = await CopyAndHashAsync(source, destination, token)
                        .ConfigureAwait(false);
                    backupEntries.Add(new SnapshotFileEntry
                    {
                        RelativePath = relativePath,
                        SizeBytes = copy.Length,
                        Sha256 = copy.Sha256,
                        Kind = "PreRestoreBackup"
                    });
                }
                else if (Directory.Exists(source))
                {
                    foreach (string file in Directory.GetFiles(
                                 source,
                                 "*",
                                 SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        string fileRelative = GetRelativePath(root, file);
                        if (string.IsNullOrEmpty(fileRelative) ||
                            fileRelative.StartsWith(".svn/", StringComparison.OrdinalIgnoreCase) ||
                            fileRelative.IndexOf("/.svn/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            !backedUpPaths.Add(fileRelative))
                        {
                            continue;
                        }

                        string destination = ResolveInsideDirectory(backupFiles, fileRelative);
                        CopyResult copy = await CopyAndHashAsync(file, destination, token)
                            .ConfigureAwait(false);
                        backupEntries.Add(new SnapshotFileEntry
                        {
                            RelativePath = fileRelative,
                            SizeBytes = copy.Length,
                            Sha256 = copy.Sha256,
                            Kind = "PreRestoreBackup"
                        });
                    }
                }
            }

            var backupManifest = new SnapshotManifest
            {
                Version = 2,
                CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Reason = "Pre-restore safety backup",
                WorkingDir = manifest.WorkingDir,
                WcRoot = root,
                Files = backupEntries,
                DeletedPaths = new List<string>(),
                Directories = new List<string>(),
                SwitchedPaths = new List<string>()
            };

            WriteAndFlush(
                Path.Combine(backupFolder, ManifestFileName),
                new UTF8Encoding(false).GetBytes(JsonUtility.ToJson(backupManifest, true)));

            return backupFolder;
        }

        private static bool PatchOutputIndicatesFailure(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;

            foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.None))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                    continue;

                if (line.StartsWith("Skipped", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Summary of conflicts", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Rejected hunks", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("C ", StringComparison.Ordinal) ||
                    line.IndexOf("failed to apply", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static Dictionary<string, string> ReadMetadata(string metaPath)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(metaPath, Encoding.UTF8))
            {
                int equals = line.IndexOf('=');
                if (equals <= 0)
                    continue;

                string key = line.Substring(0, equals).Trim();
                string value = line.Substring(equals + 1).Trim();
                result[key] = value;
            }
            return result;
        }

        private static string GetMetaValue(
            Dictionary<string, string> meta,
            string key)
        {
            return meta != null && meta.TryGetValue(key, out string value)
                ? value
                : null;
        }

        private static int CountPatchIndexLines(string patchPath)
        {
            int count = 0;
            using (var reader = new StreamReader(patchPath))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.StartsWith("Index: ", StringComparison.Ordinal))
                        count++;
                }
            }
            return count;
        }

        private static int ParseInt(string value)
        {
            return int.TryParse(value, out int parsed) ? parsed : 0;
        }

        private static string SanitizeSingleLine(string value, string fallback)
        {
            string result = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
            result = result.Replace('\r', ' ').Replace('\n', ' ');
            return result.Length > 200 ? result.Substring(0, 200) : result;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        private static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(left.Trim()).Replace('\\', '/').TrimEnd('/'),
                    Path.GetFullPath(right.Trim()).Replace('\\', '/').TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool UrlsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;

            return string.Equals(
                left.Trim().TrimEnd('/'),
                right.Trim().TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTrue(string value)
        {
            return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                   value == "1";
        }

        private static XmlDocument LoadXmlSecure(string xml)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = false
            };

            using (var stringReader = new StringReader(xml ?? string.Empty))
            using (XmlReader reader = XmlReader.Create(stringReader, settings))
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.Load(reader);
                return doc;
            }
        }

        private static string NormalizeRelativePath(string relativePath)
        {
            string normalized = (relativePath ?? string.Empty)
                .Trim()
                .Replace('\\', '/')
                .Trim('/');

            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized.Substring(2);

            if (normalized.Length == 0 ||
                normalized == "." ||
                normalized == ".." ||
                normalized.StartsWith("../", StringComparison.Ordinal) ||
                normalized.IndexOf("/../", StringComparison.Ordinal) >= 0 ||
                Path.IsPathRooted(normalized))
            {
                return string.Empty;
            }

            return normalized;
        }

        private static string ResolveInsideDirectory(string directory, string relativePath)
        {
            string normalized = NormalizeRelativePath(relativePath);
            if (string.IsNullOrEmpty(normalized))
                throw new InvalidDataException("Invalid relative path: " + relativePath);

            string dirFull = Path.GetFullPath(directory);
            string candidate = Path.GetFullPath(Path.Combine(
                dirFull,
                normalized.Replace('/', Path.DirectorySeparatorChar)));
            string prefix = dirFull.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Path escapes target directory: " + relativePath);

            return candidate;
        }

        private static string GetRelativePath(string root, string path)
        {
            string rootNorm = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/');
            string pathNorm = Path.GetFullPath(path).Replace('\\', '/');

            if (string.Equals(rootNorm, pathNorm, StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            if (!pathNorm.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            return pathNorm.Substring(rootNorm.Length + 1);
        }

        private static bool IsPathInsideDirectory(string path, string directory)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
                return false;

            string dirFull = Path.GetFullPath(directory).TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string pathFull = Path.GetFullPath(path);

            return string.Equals(pathFull, dirFull, StringComparison.OrdinalIgnoreCase) ||
                   pathFull.StartsWith(
                       dirFull + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<CopyResult> CopyAndHashAsync(
            string sourcePath,
            string destPath,
            CancellationToken token)
        {
            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            var sourceBefore = new FileInfo(sourcePath);
            long lengthBefore = sourceBefore.Length;
            long writeTicksBefore = sourceBefore.LastWriteTimeUtc.Ticks;

            using (var source = new FileStream(
                       sourcePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete,
                       81920,
                       useAsync: true))
            using (var dest = new FileStream(
                       destPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       81920,
                       useAsync: true))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;

                while ((read = await source.ReadAsync(buffer, 0, buffer.Length, token)
                           .ConfigureAwait(false)) > 0)
                {
                    await dest.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    total += read;
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                await dest.FlushAsync(token).ConfigureAwait(false);

                var sourceAfter = new FileInfo(sourcePath);
                if (!sourceAfter.Exists ||
                    sourceAfter.Length != lengthBefore ||
                    sourceAfter.LastWriteTimeUtc.Ticks != writeTicksBefore ||
                    total != lengthBefore)
                {
                    throw new IOException(
                        "File changed while it was being copied: " + sourcePath);
                }

                return new CopyResult
                {
                    Length = total,
                    Sha256 = ToHex(sha.Hash)
                };
            }
        }

        private static async Task CopyFileAtomicAsync(
            string sourcePath,
            string destPath,
            long expectedSize,
            string expectedSha256,
            CancellationToken token)
        {
            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            string tempPath = destPath + ".snapshot_tmp_" + Guid.NewGuid().ToString("N");

            try
            {
                CopyResult copy = await CopyAndHashAsync(sourcePath, tempPath, token)
                    .ConfigureAwait(false);

                if (expectedSize >= 0 && copy.Length != expectedSize)
                    throw new InvalidDataException("Restored file size mismatch: " + destPath);
                if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                    !string.Equals(copy.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Restored file SHA-256 mismatch: " + destPath);
                }

                token.ThrowIfCancellationRequested();
                ClearReadOnlyIfNeeded(destPath);

                if (File.Exists(destPath))
                {
                    File.Replace(
                        tempPath,
                        destPath,
                        destinationBackupFileName: null,
                        ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, destPath);
                }
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }

        private static async Task<FileHashResult> HashFileAsync(
            string path,
            CancellationToken token)
        {
            using (var stream = new FileStream(
                       path,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete,
                       81920,
                       useAsync: true))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;

                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, token)
                           .ConfigureAwait(false)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    total += read;
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return new FileHashResult
                {
                    Length = total,
                    Sha256 = ToHex(sha.Hash)
                };
            }
        }

        private static void WriteAndFlush(string path, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using (var stream = new FileStream(
                       path,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                try
                {
                    stream.Flush(true);
                }
                catch (PlatformNotSupportedException)
                {
                    stream.Flush();
                }
                catch (NotSupportedException)
                {
                    stream.Flush();
                }
            }
        }

        private static void DeleteFileOrDirectory(string path)
        {
            if (File.Exists(path))
            {
                ClearReadOnlyIfNeeded(path);
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                DeleteDirectorySafe(path);
            }
        }

        private static void DeleteDirectorySafe(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                return;

            ForceClearReadOnly(path);
            Directory.Delete(path, recursive: true);
        }

        private static void TryDeleteDirectory(string path)
        {
            try { DeleteDirectorySafe(path); }
            catch { }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    ClearReadOnlyIfNeeded(path);
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static void ForceClearReadOnly(string directoryPath)
        {
            if (!Directory.Exists(directoryPath))
                return;

            var stack = new Stack<string>();
            stack.Push(directoryPath);

            while (stack.Count > 0)
            {
                string current = stack.Pop();

                try
                {
                    FileAttributes dirAttrs = File.GetAttributes(current);
                    if ((dirAttrs & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if ((dirAttrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(current, dirAttrs & ~FileAttributes.ReadOnly);
                }
                catch { }

                try
                {
                    foreach (string file in Directory.GetFiles(current))
                        ClearReadOnlyIfNeeded(file);
                }
                catch { }

                try
                {
                    foreach (string dir in Directory.GetDirectories(current))
                        stack.Push(dir);
                }
                catch { }
            }
        }

        private static void ClearReadOnlyIfNeeded(string filePath)
        {
            if (!File.Exists(filePath))
                return;

            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
                return value ?? string.Empty;
            return value.Substring(0, maxLength) + "\n... (truncated)";
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null)
                return string.Empty;

            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private sealed class SvnInfoData
        {
            public string Revision;
            public string Url;
            public string RepositoryRoot;
            public string RepositoryUuid;
            public string WcRoot;
        }

        private sealed class StatusEntry
        {
            public string Path;
            public string Item;
            public string Props;
            public bool TreeConflicted;
            public bool Copied;
            public bool Switched;
            public bool WcLocked;
        }

        private sealed class CopyItem
        {
            public string RelativePath;
            public string SourcePath;
            public string Kind;
        }

        private struct CopyResult
        {
            public long Length;
            public string Sha256;
        }

        private struct FileHashResult
        {
            public long Length;
            public string Sha256;
        }

        [Serializable]
        private sealed class SnapshotFileEntry
        {
            public string RelativePath;
            public long SizeBytes;
            public string Sha256;
            public string Kind;
        }

        [Serializable]
        private sealed class SnapshotManifest
        {
            public int Version = 2;
            public string CreatedUtc;
            public string Reason;
            public string WorkingDir;
            public string WcRoot;
            public string Url;
            public string RepositoryRoot;
            public string RepositoryUuid;
            public string BaseRevision;
            public bool UnversionedOnly;
            public bool HasTrackedChanges;
            public bool Degraded;
            public bool Legacy;
            public long PatchSizeBytes;
            public string PatchSha256;
            public int TrackedChangeCount;
            public int UnversionedCount;
            public List<SnapshotFileEntry> Files = new List<SnapshotFileEntry>();
            public List<string> DeletedPaths = new List<string>();
            public List<string> Directories = new List<string>();
            public List<string> SwitchedPaths = new List<string>();
        }

        public class SnapshotInfo
        {
            public bool Exists;
            public DateTime Date;
            public string Reason;
            public int TrackedFileCount;
            public int UnversionedFileCount;
            public long SizeBytes;
            public bool HasTrackedChanges;
            public bool IsUnversionedOnly;
            public string FolderPath;

            public bool IsComplete;
            public bool IsLegacy;
            public bool IsDegraded;
            public string Url;
            public string RepositoryUuid;
            public string BaseRevision;
        }
    }
}
