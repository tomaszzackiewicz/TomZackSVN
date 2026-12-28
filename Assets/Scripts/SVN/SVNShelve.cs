using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    public class SVNShelve : SVNBase, IDisposable
    {
        private readonly string _shelfFolder;
        private CancellationTokenSource _cts;
        private int _processingFlag;
        private int _ownsProcessing;
        private int _disposed;
        private readonly SynchronizationContext _mainThreadContext;

        public SVNShelve(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            _mainThreadContext = SynchronizationContext.Current;
            _shelfFolder = Path.Combine(SVNPrefs.PersistentDataPath, "SVN_Shelves");
            Directory.CreateDirectory(_shelfFolder);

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

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "0 B";
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
            if (bytes >= 1024L) return $"{bytes / 1024.0:F2} KB";
            return $"{bytes} B";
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
                LogLine("<color=#8B0000>[Stash] Cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogLine($"<color=#FFAA00>[Stash] Unhandled:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        public void ExecuteShelve()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string name = svnUI?.ShelfNameInput?.text;
            if (string.IsNullOrWhiteSpace(name))
                name = "Stash_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");

            SafeFireAndForget(async () =>
            {
                bool success = await Shelve(name).ConfigureAwait(false);
                if (!success || Volatile.Read(ref _disposed) == 1) return;

                PostUI(() =>
                {
                    RefreshShelvesUI();
                    if (svnUI?.ShelfNameInput != null)
                        svnUI.ShelfNameInput.text = "";
                });
            });
        }

        public void ExecuteDeleteShelf(string shelfName)
        {
            SafeFireAndForget(async () =>
            {
                if (!TryEnterProcessing()) return;
                PostUI(() => RemoveShelfUI(shelfName));

                try
                {
                    string filePath = GetShelfFilePath(shelfName);
                    string filesFolder = GetAddedFilesFolder(shelfName);
                    bool removedAny = false;

                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                        removedAny = true;
                    }

                    if (Directory.Exists(filesFolder))
                    {
                        ForceClearReadOnly(new DirectoryInfo(filesFolder));
                        Directory.Delete(filesFolder, true);
                        removedAny = true;
                    }

                    LogLine(removedAny
                        ? $"<color=green>[Stash]</color> Deleted: {EscapeForTMP(shelfName)}"
                        : $"<color=yellow>[Stash]</color> Shelf '{EscapeForTMP(shelfName)}' not found.");
                }
                catch (Exception ex)
                {
                    LogLine($"<color=#FFAA00>Delete failed:</color> {EscapeForTMP(ex.Message)}");
                }
                finally
                {
                    ExitProcessing();
                    if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                        PostUI(() => RefreshShelvesUI());
                }
            });
        }

        public void Button_RefreshShelvesUI() => RefreshShelvesUI();

        public async Task<bool> Shelve(string shelfName, bool requireCleanWorkingCopy = true)
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Stash] Another operation is already running.</color>");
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
                    LogLine("<color=#FF9900>[Stash] Invalid working directory.</color>");
                    return false;
                }

                shelfName = SanitizeShelfName(shelfName);
                string patchPath = GetShelfFilePath(shelfName);
                string addedFilesPath = GetAddedFilesFolder(shelfName);

                LogLine($"[Stash] Working directory: {EscapeForTMP(root)}");
                LogLine($"[Stash] Shelf name: {EscapeForTMP(shelfName)}");

                LogLine("[Stash] Reading SVN status...");
                string statusOutput = await SvnRunner.RunAsync("status", root, false, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(statusOutput))
                {
                    LogLine("<color=yellow>[Stash] No changes detected.</color>");
                    return true;
                }

                int statusLineCount = statusOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                LogLine($"[Stash] Detected {statusLineCount} changed/untracked items.");

                var unversionedFiles = new List<string>();
                var addedFiles = new List<string>();
                var addedDirs = new List<string>();
                ParseShelveSets(statusOutput, root, unversionedFiles, addedFiles, addedDirs);

                LogLine("[Stash] Creating patch...");
                string diff = await SvnRunner.RunAsync("diff", root, false, token).ConfigureAwait(false);
                bool hasTrackedChanges = !string.IsNullOrWhiteSpace(diff);

                List<string> binaryModified = ParseBinaryModifiedFromDiff(diff, root);
                if (binaryModified.Count > 0)
                {
                    LogLine($"<color=yellow>[Stash] {binaryModified.Count} binary file(s) detected (not patchable) — copying directly to shelf.</color>");
                }

                if (File.Exists(patchPath)) File.Delete(patchPath);
                if (Directory.Exists(addedFilesPath))
                {
                    ForceClearReadOnly(new DirectoryInfo(addedFilesPath));
                    Directory.Delete(addedFilesPath, true);
                }
                Directory.CreateDirectory(addedFilesPath);

                if (hasTrackedChanges)
                {
                    LogLine("[Stash] Saving tracked changes...");
                    string normalizedDiff = diff.Replace("\r\n", "\n");
                    await File.WriteAllTextAsync(patchPath, normalizedDiff, new UTF8Encoding(false), token).ConfigureAwait(false);
                }
                else
                {
                    await File.WriteAllTextAsync(patchPath, string.Empty, token).ConfigureAwait(false);
                }

                var copySet = unversionedFiles
                    .Concat(addedFiles)
                    .Concat(binaryModified)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (copySet.Count > 0)
                {
                    LogLine($"[Stash] Saving {copySet.Count} file(s)/folder(s) directly to shelf...");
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
                            File.Copy(sourcePath, destinationPath, true);
                        else if (Directory.Exists(sourcePath))
                            CopyDirectory(sourcePath, destinationPath);
                    }
                }

                token.ThrowIfCancellationRequested();
                LogLine("[Stash] Reverting tracked changes...");
                await SvnRunner.RunAsync("revert -R .", root, true, token).ConfigureAwait(false);
                LogLine("[Stash] Revert completed.");

                var deleteFromDisk = unversionedFiles
                    .Concat(addedFiles)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (deleteFromDisk.Count > 0)
                {
                    LogLine($"[Stash] Removing {deleteFromDisk.Count} item(s) from workspace...");

                    var deleteTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var reg = token.Register(() => deleteTcs.TrySetCanceled(token));

                    PostUI(() =>
                    {
                        try
                        {
                            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
                            int failedCount = 0;

                            foreach (string path in deleteFromDisk)
                            {
                                if (!File.Exists(path) && !Directory.Exists(path)) continue;

                                string relToProj = Path.GetRelativePath(projectRoot, path).Replace("\\", "/");
                                bool deleted = false;

#if UNITY_EDITOR
                                if (!string.IsNullOrEmpty(relToProj) && !relToProj.StartsWith(".."))
                                {
                                    deleted = UnityEditor.AssetDatabase.DeleteAsset(relToProj);
                                }
#endif

                                if (!deleted)
                                {
                                    try
                                    {
                                        if (File.Exists(path))
                                        {
                                            File.SetAttributes(path, FileAttributes.Normal);
                                            File.Delete(path);
                                            deleted = true;
                                        }
                                        else if (Directory.Exists(path))
                                        {
                                            ForceClearReadOnly(new DirectoryInfo(path));
                                            Directory.Delete(path, true);
                                            deleted = true;
                                        }

                                        if (deleted)
                                        {
                                            string metaPath = path + ".meta";
                                            if (File.Exists(metaPath))
                                            {
                                                File.SetAttributes(metaPath, FileAttributes.Normal);
                                                File.Delete(metaPath);
                                            }
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        SVNLogBridge.LogWarning($"[Stash] Fallback delete failed for {EscapeForTMP(Path.GetFileName(path))}: {EscapeForTMP(ex.Message)}");
                                        failedCount++;
                                    }
                                }
                            }

#if UNITY_EDITOR
                            UnityEditor.AssetDatabase.Refresh();
#endif

                            deleteTcs.TrySetResult(failedCount == 0);
                        }
                        catch (Exception ex)
                        {
                            deleteTcs.TrySetException(ex);
                        }
                    });

                    bool allDeleted = await deleteTcs.Task.ConfigureAwait(false);

                    if (!allDeleted)
                    {
                        LogLine("<color=#FFAA00>[Stash] Warning: Some untracked files could not be deleted (may be locked by IDE).</color>");
                    }
                }

                foreach (string dir in addedDirs.OrderByDescending(d => d.Length))
                {
                    try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
                }

                string finalStatus = await SvnRunner.RunAsync("status --ignore-externals", root, false, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(finalStatus))
                {
                    int dirtyLines = finalStatus.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                    if (requireCleanWorkingCopy)
                    {
                        LogLine($"<color=#FF9900>[Stash] Shelf saved, but {dirtyLines} item(s) still remain in working copy — check for leftovers (e.g. locked/ignored files).</color>");
                        return false;
                    }

                    LogLine("<color=#FFAA00>[Stash] Working copy still has items (non-critical).</color>");
                }

                LogLine($"<color=#55FF55>[Stash] Successfully saved: {EscapeForTMP(shelfName)}</color>");
                CleanupOldPatchFiles();

                if (manager != null)
                    await manager.RefreshStatus(force: true).ConfigureAwait(false);

                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Stash] Cancelled.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine($"<color=#FF9900>[Stash] FAILED:\n{EscapeForTMP(ex.ToString())}</color>");
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                SVNShared.CancelAndDisposeLater(cts);
                ExitProcessing();
            }
        }

        private static void ParseShelveSets(
            string statusOutput,
            string rootPath,
            List<string> unversionedFiles,
            List<string> addedFiles,
            List<string> addedDirs)
        {
            if (string.IsNullOrWhiteSpace(statusOutput)) return;

            foreach (string rawLine in statusOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (string.IsNullOrWhiteSpace(rawLine)) continue;
                string line = rawLine.TrimEnd();
                if (line.Length < 8) continue;

                char status = line[0];
                if (status != '?' && status != 'A') continue;

                string relativePath = line.Substring(8).Trim();
                if (string.IsNullOrWhiteSpace(relativePath)) continue;

                string fullPath = Path.GetFullPath(Path.Combine(rootPath, relativePath));

                if (status == '?')
                {
                    if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) continue;
                    unversionedFiles.Add(fullPath);
                }
                else
                {
                    if (Directory.Exists(fullPath))
                        addedDirs.Add(fullPath);
                    else if (File.Exists(fullPath))
                        addedFiles.Add(fullPath);
                }
            }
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

        public void ExecuteUnshelve(string selectedShelf)
        {
            SafeFireAndForget(async () =>
            {
                await Unshelve(selectedShelf).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                    PostUI(() => RefreshShelvesUI());
            });
        }

        public async Task<bool> Unshelve(string shelfName)
        {
            if (!TryEnterProcessing())
            {
                LogLine("<color=#FFAA00>[Stash] Another operation is already running.</color>");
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
                    LogLine("<color=#FF9900>[Stash] Invalid working directory.</color>");
                    return false;
                }

                string patchPath = GetShelfFilePath(shelfName);
                string addedFilesPath = GetAddedFilesFolder(shelfName);

                if (!File.Exists(patchPath))
                {
                    LogLine($"<color=#FFAA00>[Stash] Shelf not found: {EscapeForTMP(shelfName)}</color>");
                    return false;
                }

                try
                {
                    string preStatus = await SvnRunner.RunAsync("status --ignore-externals", root, false, token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(preStatus))
                        LogLine("<color=yellow>[Stash] Warning: working copy has local changes — restore may produce conflicts/rejects.</color>");
                }
                catch { }

                token.ThrowIfCancellationRequested();
                LogLine($"[Stash] Restoring tracked changes from '{EscapeForTMP(shelfName)}'...");

                string output = await SvnRunner.RunAsync(
                    $"patch --ignore-whitespace {QuoteSvnArg(patchPath)} {QuoteSvnArg(root)}",
                    root, true, token).ConfigureAwait(false);
                string safeOutput = output ?? string.Empty;

                bool patchFailed = safeOutput.Contains("reject", StringComparison.OrdinalIgnoreCase) ||
                                   safeOutput.Contains("failed to apply", StringComparison.OrdinalIgnoreCase) ||
                                   safeOutput.Contains("Can't open file", StringComparison.OrdinalIgnoreCase);

                if (patchFailed)
                {
                    string errorMsg = safeOutput.Length > 500 ? safeOutput.Substring(0, 500) + "\n... (truncated)" : safeOutput;
                    LogLine($"<color=#FFAA00>[Stash] SVN Patch failed. Details:\n{EscapeForTMP(errorMsg)}</color>");
                    return false;
                }

                token.ThrowIfCancellationRequested();
                if (Directory.Exists(addedFilesPath))
                {
                    LogLine("[Stash] Restoring unversioned/binary files...");
                    CopyDirectory(addedFilesPath, root);
                }

                try
                {
                    File.Delete(patchPath);
                    if (Directory.Exists(addedFilesPath))
                    {
                        ForceClearReadOnly(new DirectoryInfo(addedFilesPath));
                        Directory.Delete(addedFilesPath, true);
                    }
                }
                catch { }

                LogLine("[Stash] Refreshing workspace...");
                if (manager != null)
                    await manager.RefreshStatus().ConfigureAwait(false);

                LogLine($"<color=green>[Stash] Successfully restored: {EscapeForTMP(shelfName)}</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                LogLine("<color=#8B0000>[Stash] Restore cancelled.</color>");
                return false;
            }
            catch (Exception ex)
            {
                LogLine($"<color=#FFAA00>[Stash] Restore failed: {EscapeForTMP(ex.Message)}</color>");
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _cts, null, cts);
                SVNShared.CancelAndDisposeLater(cts);
                ExitProcessing();
            }
        }

        private void RemoveShelfUI(string shelfName)
        {
            if (svnUI?.ShelfListContainer == null) return;
            Transform container = svnUI.ShelfListContainer.content;

            for (int i = container.childCount - 1; i >= 0; i--)
            {
                var child = container.GetChild(i);
                var ui = child.GetComponent<ShelfItemUI>();
                if (ui != null && ui.NameText != null && ui.NameText.text == shelfName)
                {
                    UnityEngine.Object.Destroy(child.gameObject);
                    return;
                }
            }
        }

        public async Task<List<ShelfInfo>> GetShelvesList()
        {
            return await Task.Run(() =>
            {
                var result = new List<ShelfInfo>();
                try
                {
                    var dirInfo = new DirectoryInfo(_shelfFolder);
                    if (!dirInfo.Exists) return result;

                    foreach (var fileInfo in dirInfo.GetFiles("*.patch"))
                    {
                        var info = new ShelfInfo
                        {
                            Name = Path.GetFileNameWithoutExtension(fileInfo.Name),
                            Date = fileInfo.LastWriteTime,
                            SizeBytes = fileInfo.Length
                        };

                        try
                        {
                            int fileCount = 0;
                            using var reader = new StreamReader(fileInfo.FullName);
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (line.StartsWith("Index: ")) fileCount++;
                            }
                            info.FileCount = fileCount;
                        }
                        catch { info.FileCount = 0; }

                        result.Add(info);
                    }
                }
                catch { }

                return result.OrderByDescending(i => i.Date).ToList();
            }).ConfigureAwait(false);
        }

        public async void RefreshShelvesUI()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            List<ShelfInfo> shelfInfos = await GetShelvesList().ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            PostUI(() => RefreshShelvesUIInternal(shelfInfos));
        }

        private void RefreshShelvesUIInternal(List<ShelfInfo> shelfInfos)
        {
            if (svnUI?.ShelfListContainer == null) return;
            Transform container = svnUI.ShelfListContainer.content;

            for (int i = container.childCount - 1; i >= 0; i--)
            {
                var child = container.GetChild(i);
                if (child != null) UnityEngine.Object.Destroy(child.gameObject);
            }

            if (shelfInfos.Count == 0)
            {
                if (svnUI.ShelfItemPrefab != null)
                {
                    GameObject emptyItem = UnityEngine.Object.Instantiate(svnUI.ShelfItemPrefab, container);
                    var ui = emptyItem.GetComponent<ShelfItemUI>();
                    if (ui != null)
                    {
                        if (ui.NameText != null) ui.NameText.text = "<color=yellow>No shelves found.</color>";
                        if (ui.DateText != null) ui.DateText.text = "";
                        if (ui.FilesLabel != null) ui.FilesLabel.text = "";
                        if (ui.SizeLabel != null) ui.SizeLabel.text = "";
                        if (ui.RestoreButton != null) ui.RestoreButton.gameObject.SetActive(false);
                        if (ui.DeleteButton != null) ui.DeleteButton.gameObject.SetActive(false);
                    }
                }
                else
                {
                    SVNLogBridge.LogLine("<color=yellow>No shelves found.</color>");
                }
            }
            else
            {
                foreach (var info in shelfInfos)
                {
                    if (svnUI.ShelfItemPrefab == null) break;
                    string filePath = GetShelfFilePath(info.Name);
                    if (!File.Exists(filePath))
                    {
                        SVNLogBridge.LogLine($"<color=yellow>[Stash]</color> Stale entry '{EscapeForTMP(info.Name)}' ignored.");
                        continue;
                    }

                    GameObject item = UnityEngine.Object.Instantiate(svnUI.ShelfItemPrefab, container);
                    var ui = item.GetComponent<ShelfItemUI>();
                    if (ui != null)
                    {
                        if (ui.RestoreButton != null) ui.RestoreButton.onClick.RemoveAllListeners();
                        if (ui.DeleteButton != null) ui.DeleteButton.onClick.RemoveAllListeners();

                        if (ui.NameText != null) ui.NameText.text = info.Name;
                        if (ui.DateText != null) ui.DateText.text = info.Date.ToString("yyyy-MM-dd HH:mm");

                        if (ui.FilesLabel != null)
                            ui.FilesLabel.text = $"Files: {info.FileCount}";
                        if (ui.SizeLabel != null)
                            ui.SizeLabel.text = $"Size: {FormatSize(info.SizeBytes)}";

                        string currentName = info.Name;
                        if (ui.RestoreButton != null) ui.RestoreButton.onClick.AddListener(() => ExecuteUnshelve(currentName));
                        if (ui.DeleteButton != null) ui.DeleteButton.onClick.AddListener(() => ExecuteDeleteShelf(currentName));
                    }
                }
            }

            if (container is RectTransform rect)
                LayoutRebuilder.ForceRebuildLayoutImmediate(rect);
        }

        public void CleanupOldPatchFiles()
        {
            try
            {
                if (!Directory.Exists(_shelfFolder)) return;

                foreach (var file in Directory.EnumerateFiles(_shelfFolder, "*.patch"))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                            info.Delete();
                    }
                    catch { }
                }

                foreach (var dir in Directory.EnumerateDirectories(_shelfFolder, "*_Files"))
                {
                    try
                    {
                        var info = new DirectoryInfo(dir);
                        if (info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                        {
                            ForceClearReadOnly(info);
                            info.Delete(true);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private string GetAddedFilesFolder(string shelfName)
        {
            string safeName = SanitizeShelfName(shelfName);
            return Path.Combine(_shelfFolder, safeName + "_Files");
        }

        private string GetShelfFilePath(string name)
        {
            string safeName = SanitizeShelfName(name);
            return Path.Combine(_shelfFolder, safeName + ".patch");
        }

        private static string SanitizeShelfName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return $"Shelf_{DateTime.Now:yyyyMMdd_HHmmss}";

            char[] invalidChars = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(name.Length);

            foreach (char c in name)
                builder.Append(invalidChars.Contains(c) ? '_' : c);

            string result = builder.ToString().Trim();
            return string.IsNullOrWhiteSpace(result)
                ? $"Shelf_{DateTime.Now:yyyyMMdd_HHmmss}"
                : result;
        }

        private void ForceClearReadOnly(DirectoryInfo directory)
        {
            if (!directory.Exists) return;

            foreach (FileInfo file in directory.GetFiles())
            {
                if ((file.Attributes & FileAttributes.ReadOnly) == FileAttributes.ReadOnly)
                {
                    file.Attributes = FileAttributes.Normal;
                }
            }

            foreach (DirectoryInfo subDir in directory.GetDirectories())
            {
                ForceClearReadOnly(subDir);
            }
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            if (!Directory.Exists(sourceDir)) return;
            Directory.CreateDirectory(destDir);

            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, destFile, true);
            }

            foreach (string dir in Directory.GetDirectories(sourceDir))
            {
                string destSubDir = Path.Combine(destDir, Path.GetFileName(dir));
                CopyDirectory(dir, destSubDir);
            }
        }

        public class ShelfInfo
        {
            public string Name;
            public DateTime Date;
            public int FileCount;
            public long SizeBytes;
        }
    }
}