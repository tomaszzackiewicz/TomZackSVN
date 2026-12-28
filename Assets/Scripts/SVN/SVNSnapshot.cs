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
    public class SVNSnapshot : SVNBase, IDisposable
    {
        private const string SnapshotName = "CurrentSnapshot";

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
                var cts = Volatile.Read(ref _cts);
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
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private static string QuoteSvnArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            string escaped = SVNShared.EscapeSvnArg(value);
            if (escaped.StartsWith("\"") && escaped.EndsWith("\"") && escaped.Length >= 2)
                return escaped;
            return $"\"{escaped}\"";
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
                LogLine($"<color=#FFAA00>[Snapshot] Unhandled:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        private string GetProjectFolder()
        {
            string wd = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(wd))
                return _rootFolder;

            string normalized = wd.Replace('\\', '/').Trim().TrimEnd('/');

            string hash;
            using (var md5 = MD5.Create())
            {
                byte[] hashBytes = md5.ComputeHash(Encoding.UTF8.GetBytes(normalized.ToUpperInvariant()));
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

            return Path.Combine(_rootFolder, $"{safeName}_{hash}");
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
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Snapshot] Cannot delete — another snapshot operation is running.</color>");
                return;
            }

            try
            {
                string folder = GetProjectFolder();
                string patchPath = GetSnapshotFilePath();
                string addedFilesPath = GetAddedFilesFolder();
                string metaPath = GetMetadataPath();

                if (File.Exists(patchPath)) File.Delete(patchPath);
                if (Directory.Exists(addedFilesPath))
                {
                    ForceClearReadOnly(new DirectoryInfo(addedFilesPath));
                    Directory.Delete(addedFilesPath, true);
                }
                if (File.Exists(metaPath)) File.Delete(metaPath);

                LogLine($"<color=yellow>[Snapshot] Snapshot deleted.\nPath: {EscapeForTMP(folder)}</color>");
            }
            catch (Exception ex)
            {
                LogLine($"<color=#FFAA00>[Snapshot] Delete failed:</color> {EscapeForTMP(ex.Message)}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        public Task<bool> CreateSnapshotForRepairAsync(string reason = "Pre-Repair")
        {
            return CreateSnapshotAsync(reason, unversionedOnly: false);
        }

        public async Task<bool> CreateSnapshotAsync(string reason = null, bool unversionedOnly = false)
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Snapshot] Another operation is already running.</color>");
                return false;
            }

            var cts = new CancellationTokenSource();
            var prevCts = Interlocked.Exchange(ref _cts, cts);
            if (prevCts != null && !ReferenceEquals(prevCts, cts))
                SVNShared.CancelAndDisposeLater(prevCts);
            CancellationToken token = cts.Token;

            try
            {
                var manager = svnManager;
                if (manager != null)
                    await manager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string root = manager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    LogLine("<color=#FF9900>[Snapshot] Invalid working directory.</color>");
                    return false;
                }

                string wcDbPath = Path.Combine(root, ".svn", "wc.db");
                if (!File.Exists(wcDbPath))
                {
                    LogLine("<color=#FFAA00>[Snapshot] Working copy has no .svn (already removed or never existed) — snapshot skipped.</color>");
                    return false;
                }

                string projectFolder = GetProjectFolder();
                Directory.CreateDirectory(projectFolder);

                string patchPath = Path.Combine(projectFolder, SnapshotName + ".patch");
                string addedFilesPath = Path.Combine(projectFolder, SnapshotName + "_Files");

                string safeReason = reason ?? "Manual";
                LogLine($"[Snapshot] Creating snapshot ({EscapeForTMP(safeReason)})...\nDestination: {EscapeForTMP(projectFolder)}");

                string statusOutput = await SvnRunner.RunAsync("status", root, false, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(statusOutput))
                {
                    LogLine($"<color=yellow>[Snapshot] Working copy is clean. Creating empty snapshot.\nPath: {EscapeForTMP(projectFolder)}</color>");
                }
                else
                {
                    int statusLineCount = statusOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                    LogLine($"[Snapshot] Detected {statusLineCount} changed/untracked items.");
                }

                List<string> unversionedFiles = ParseUnversionedFiles(statusOutput, root);

                string diff = string.Empty;
                bool hasTrackedChanges = false;
                List<string> binaryModified = new List<string>();

                if (!unversionedOnly)
                {
                    LogLine("[Snapshot] Generating patch...");
                    diff = await SvnRunner.RunAsync("diff", root, false, token).ConfigureAwait(false);
                    hasTrackedChanges = !string.IsNullOrWhiteSpace(diff);

                    binaryModified = ParseBinaryModifiedFromDiff(diff, root);
                    if (binaryModified.Count > 0)
                        LogLine($"<color=yellow>[Snapshot] {binaryModified.Count} binary file(s) detected (not patchable) — backing up directly.</color>");
                }
                else
                {
                    LogLine("<color=yellow>[Snapshot] Unversioned-only mode. Skipping diff generation.</color>");
                }

                token.ThrowIfCancellationRequested();

                if (File.Exists(patchPath)) File.Delete(patchPath);
                if (Directory.Exists(addedFilesPath))
                {
                    ForceClearReadOnly(new DirectoryInfo(addedFilesPath));
                    Directory.Delete(addedFilesPath, true);
                }
                Directory.CreateDirectory(addedFilesPath);

                string normalizedDiff = hasTrackedChanges ? diff.Replace("\r\n", "\n") : string.Empty;
                await File.WriteAllTextAsync(patchPath, normalizedDiff, new UTF8Encoding(false), token).ConfigureAwait(false);

                var copySet = unversionedFiles
                    .Concat(binaryModified)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (copySet.Count > 0)
                {
                    LogLine($"[Snapshot] Backing up {copySet.Count} file(s)/folder(s)...");
                    foreach (string sourcePath in copySet)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!File.Exists(sourcePath) && !Directory.Exists(sourcePath)) continue;

                        string relativePath = Path.GetRelativePath(root, sourcePath);
                        string destinationPath = Path.Combine(addedFilesPath, relativePath);
                        string destinationDirectory = Path.GetDirectoryName(destinationPath);

                        if (!string.IsNullOrWhiteSpace(destinationDirectory))
                            Directory.CreateDirectory(destinationDirectory);

                        if (File.Exists(sourcePath))
                            CopyFileOverwrite(sourcePath, destinationPath);
                        else if (Directory.Exists(sourcePath))
                            CopyDirectory(sourcePath, destinationPath);
                    }
                }

                WriteMetadata(safeReason, hasTrackedChanges, unversionedFiles.Count, unversionedOnly, root);

                LogLine($"<color=#55FF55>[Snapshot] Successfully created ({EscapeForTMP(safeReason)})\nSaved to: {EscapeForTMP(projectFolder)}</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Snapshot] Cancelled.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine($"<color=#FF9900>[Snapshot] FAILED:\n{EscapeForTMP(ex.ToString())}</color>");
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                SVNShared.CancelAndDisposeLater(cts);
                ExitProcessing();
            }
        }

        private async Task<bool> RestoreSnapshotAsync()
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Snapshot] Another operation is already running.</color>");
                return false;
            }

            var cts = new CancellationTokenSource();
            var prevCts = Interlocked.Exchange(ref _cts, cts);
            if (prevCts != null && !ReferenceEquals(prevCts, cts))
                SVNShared.CancelAndDisposeLater(prevCts);
            CancellationToken token = cts.Token;

            try
            {
                var manager = svnManager;
                if (manager != null)
                    await manager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string root = manager?.WorkingDir;
                string projectFolder = GetProjectFolder();
                string patchPath = Path.Combine(projectFolder, SnapshotName + ".patch");
                string addedFilesPath = Path.Combine(projectFolder, SnapshotName + "_Files");
                string metaPath = Path.Combine(projectFolder, SnapshotName + ".meta");

                if (!File.Exists(patchPath))
                {
                    LogLine($"<color=#FFAA00>[Snapshot] No snapshot found to restore.\nExpected at: {EscapeForTMP(projectFolder)}</color>");
                    return false;
                }

                if (string.IsNullOrWhiteSpace(root) || string.Equals(projectFolder, _rootFolder, StringComparison.OrdinalIgnoreCase))
                {
                    LogLine("<color=#FF9900>[Snapshot] Cannot verify project ownership — load a project first.</color>");
                    return false;
                }

                bool isUnversionedOnly = false;
                string snapshotWorkingDir = null;
                if (File.Exists(metaPath))
                {
                    try
                    {
                        string[] lines = File.ReadAllLines(metaPath);
                        foreach (string l in lines)
                        {
                            if (l.StartsWith("UnversionedOnly="))
                                isUnversionedOnly = l.Substring(16) == "1";
                            else if (l.StartsWith("WorkingDir="))
                                snapshotWorkingDir = l.Substring(11).Trim();
                        }
                    }
                    catch { }
                }

                if (!string.IsNullOrWhiteSpace(snapshotWorkingDir))
                {
                    string currentNorm = root.Replace('\\', '/').Trim().TrimEnd('/');
                    string snapNorm = snapshotWorkingDir.Replace('\\', '/').Trim().TrimEnd('/');
                    if (!string.Equals(currentNorm, snapNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        LogLine(
                            $"<color=#FF4444><b>[Snapshot] MISMATCH — this snapshot belongs to another project!</b></color>\n" +
                            $"Snapshot: {EscapeForTMP(snapshotWorkingDir)}\nCurrent:  {EscapeForTMP(root)}");
                        return false;
                    }
                }

                token.ThrowIfCancellationRequested();

                if (isUnversionedOnly)
                {
                    LogLine($"<color=yellow>[Snapshot] Unversioned-only mode detected. Restoring files directly from:\n{EscapeForTMP(projectFolder)}</color>");

                    if (Directory.Exists(addedFilesPath))
                    {
                        CopyDirectory(addedFilesPath, root);
                        LogLine("<color=green>[Snapshot] Unversioned files restored successfully.</color>");
                    }
                    else
                    {
                        LogLine("<color=yellow>[Snapshot] No unversioned files backup found.</color>");
                    }
                }
                else
                {
                    LogLine("[Snapshot] Full snapshot detected. Pre-flight check: Verifying working copy...");

                    string currentStatus = await SvnRunner.RunAsync("status --ignore-externals", root, false, token).ConfigureAwait(false);
                    bool hasVersionedChanges = false;

                    foreach (string rawLine in (currentStatus ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (rawLine.Length < 1) continue;
                        char col0 = rawLine[0];
                        char col1 = rawLine.Length > 1 ? rawLine[1] : ' ';
                        if (col0 == '?' || col0 == 'I' || col0 == 'X') continue;
                        if (col0 != ' ' || col1 != ' ') { hasVersionedChanges = true; break; }
                    }

                    if (hasVersionedChanges)
                    {
                        LogLine(
                            "<color=#FF4444><b>[Snapshot] RESTORE BLOCKED</b></color>\n" +
                            "Your working copy has uncommitted VERSIONED changes. Restoring now could corrupt your current files.\n\n" +
                            "<b>What to do:</b>\n" +
                            "1. If you want to keep current changes -> Use <b>Shelve</b> first, then restore snapshot.\n" +
                            "2. If you want to discard current changes -> Use <b>Revert</b> first, then restore snapshot.");
                        return false;
                    }

                    token.ThrowIfCancellationRequested();
                    LogLine("<color=green>[Snapshot] Working copy is clean. Applying patch...</color>");

                    string output = await SvnRunner.RunAsync(
                        $"patch --ignore-whitespace {QuoteSvnArg(patchPath)} {QuoteSvnArg(root)}",
                        root, true, token).ConfigureAwait(false);

                    string safeOutput = output ?? string.Empty;
                    bool patchFailed = safeOutput.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
                                       safeOutput.Contains("failed to apply", StringComparison.OrdinalIgnoreCase) ||
                                       safeOutput.Contains("Can't open file", StringComparison.OrdinalIgnoreCase);

                    if (patchFailed)
                    {
                        string errorMsg = safeOutput.Length > 500
                            ? safeOutput.Substring(0, 500) + "\n... (truncated)"
                            : safeOutput;

                        LogLine($"<color=#FFAA00>[Snapshot] SVN Patch failed (working copy may be partially patched — inspect status!). Details:\n{EscapeForTMP(errorMsg)}</color>");
                        return false;
                    }

                    LogLine("<color=green>[Snapshot] Patch applied successfully.</color>");

                    token.ThrowIfCancellationRequested();
                    if (Directory.Exists(addedFilesPath))
                    {
                        LogLine("[Snapshot] Restoring unversioned/binary files...");
                        CopyDirectory(addedFilesPath, root);
                    }
                }

                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return true;

                LogLine("[Snapshot] Refreshing workspace...");

#if UNITY_EDITOR
                var refreshTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var reg = token.Register(() => refreshTcs.TrySetCanceled(token));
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
                await Task.WhenAny(refreshTcs.Task, Task.Delay(TimeSpan.FromSeconds(10), token)).ConfigureAwait(false);
                if (refreshTcs.Task.IsFaulted)
                    await refreshTcs.Task.ConfigureAwait(false);
#endif

                if (manager != null && Volatile.Read(ref _disposed) == 0)
                    await manager.RefreshStatus().ConfigureAwait(false);

                LogLine($"<color=#55FF55>[Snapshot] Restore process completed successfully (from: {EscapeForTMP(projectFolder)}).</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Snapshot] Restore cancelled.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine($"<color=#FFAA00>[Snapshot] Restore failed: {EscapeForTMP(ex.Message)}</color>");
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                SVNShared.CancelAndDisposeLater(cts);
                ExitProcessing();
            }
        }

        public SnapshotInfo GetCurrentSnapshotInfo()
        {
            string patchPath = GetSnapshotFilePath();

            if (!File.Exists(patchPath))
                return null;

            var info = new SnapshotInfo
            {
                Exists = true,
                FolderPath = GetProjectFolder(),
                Date = File.GetLastWriteTime(patchPath),
                SizeBytes = new FileInfo(patchPath).Length
            };

            string filesFolder = GetAddedFilesFolder();
            if (Directory.Exists(filesFolder))
            {
                try
                {
                    var files = Directory.GetFiles(filesFolder, "*", SearchOption.AllDirectories);
                    info.UnversionedFileCount = files.Length;
                    foreach (string f in files)
                    {
                        try { info.SizeBytes += new FileInfo(f).Length; } catch { }
                    }
                }
                catch { }
            }

            try
            {
                int fileCount = 0;
                using var reader = new StreamReader(patchPath);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.StartsWith("Index: ")) fileCount++;
                }
                info.TrackedFileCount = fileCount;
            }
            catch { }

            string metaPath = GetMetadataPath();
            if (File.Exists(metaPath))
            {
                try
                {
                    string[] lines = File.ReadAllLines(metaPath);
                    foreach (string l in lines)
                    {
                        if (l.StartsWith("Reason=")) info.Reason = l.Substring(7);
                        else if (l.StartsWith("Tracked=")) info.HasTrackedChanges = l.Substring(8) == "1";
                        else if (l.StartsWith("UnversionedOnly=")) info.IsUnversionedOnly = l.Substring(16) == "1";
                    }
                }
                catch { }
            }

            return info;
        }

        private List<string> ParseUnversionedFiles(string statusOutput, string rootPath)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(statusOutput)) return result;

            foreach (string rawLine in statusOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(rawLine)) continue;
                string line = rawLine.TrimEnd();
                if (line.Length < 8 || line[0] != '?') continue;

                string relativePath = line.Substring(8).Trim();
                if (string.IsNullOrWhiteSpace(relativePath)) continue;

                string fullPath = Path.GetFullPath(Path.Combine(rootPath, relativePath));
                if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) continue;

                result.Add(fullPath);
            }

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<string> ParseBinaryModifiedFromDiff(string diff, string root)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(diff)) return result;

            string pendingIndex = null;
            foreach (string rawLine in diff.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                if (line.Length == 0) continue;

                if (line.StartsWith("Index: ", StringComparison.Ordinal))
                {
                    pendingIndex = line.Substring("Index: ".Length).Trim();
                    continue;
                }

                bool isDiffContentLine = line[0] == '+' || line[0] == '-';

                if (pendingIndex != null && !isDiffContentLine &&
                    line.IndexOf("Cannot display", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    line.IndexOf("binary", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string fullPath = Path.GetFullPath(Path.Combine(root, pendingIndex.Replace('/', Path.DirectorySeparatorChar)));
                    if (File.Exists(fullPath))
                        result.Add(fullPath);
                    pendingIndex = null;
                    continue;
                }

                if (isDiffContentLine)
                    pendingIndex = null;
            }

            return result;
        }

        private void WriteMetadata(string reason, bool hasTracked, int unversionedCount, bool unversionedOnly, string workingDir)
        {
            try
            {
                string metaPath = GetMetadataPath();
                var sb = new StringBuilder();
                sb.AppendLine($"Reason={reason ?? "Manual"}");
                sb.AppendLine($"Date={DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine($"WorkingDir={workingDir ?? ""}");
                sb.AppendLine($"Tracked={(hasTracked ? 1 : 0)}");
                sb.AppendLine($"Unversioned={unversionedCount}");
                sb.AppendLine($"UnversionedOnly={(unversionedOnly ? 1 : 0)}");
                File.WriteAllText(metaPath, sb.ToString());
            }
            catch { }
        }

        private string GetSnapshotFilePath()
        {
            string folder = GetProjectFolder();
            return Path.Combine(folder, SnapshotName + ".patch");
        }

        private string GetAddedFilesFolder()
        {
            string folder = GetProjectFolder();
            return Path.Combine(folder, SnapshotName + "_Files");
        }

        private string GetMetadataPath()
        {
            string folder = GetProjectFolder();
            return Path.Combine(folder, SnapshotName + ".meta");
        }

        private static void ForceClearReadOnly(DirectoryInfo directory)
        {
            if (!directory.Exists) return;

            foreach (FileInfo file in directory.GetFiles())
            {
                if ((file.Attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                    file.Attributes = FileAttributes.Normal;
            }

            foreach (DirectoryInfo subDir in directory.GetDirectories())
                ForceClearReadOnly(subDir);
        }

        private static void CopyFileOverwrite(string sourceFile, string destFile)
        {
            if (File.Exists(destFile))
            {
                try
                {
                    var attrs = File.GetAttributes(destFile);
                    if ((attrs & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                        File.SetAttributes(destFile, attrs & ~FileAttributes.ReadOnly);
                }
                catch { }
            }
            File.Copy(sourceFile, destFile, true);
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            if (!Directory.Exists(sourceDir)) return;
            Directory.CreateDirectory(destDir);

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(file));
                CopyFileOverwrite(file, destFile);
            }

            foreach (string dir in Directory.GetDirectories(sourceDir))
            {
                string destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
                CopyDirectory(dir, destSubDir);
            }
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
        }
    }
}
