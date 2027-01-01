using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEngine;
using SFB;

namespace SVN.Core
{
    public class SVNRevision : SVNBase, IDisposable
    {
        private const float DoubleClickThreshold = 5.0f;
        private const int MaxLogLines = 300;

        private float _lastUpdateToRevClickTime;
        private string _pendingRevision;

        private float _lastRevertClickTime;
        private string _pendingRevertInput;

        private float _lastRevertPathClickTime;
        private string _pendingRevertPathKey;

        private int _processingFlag;
        private int _ownsProcessing;
        private int _disposed;
        private CancellationTokenSource _operationCts;
        private readonly object _timerLock = new();
        private readonly Stopwatch _operationStopwatch = new();

        private sealed class SvnStatusEntry
        {
            public string Path;
            public string Item;
            public string Props;
            public bool TreeConflicted;

            public bool IsConflicted =>
                TreeConflicted ||
                string.Equals(Item, "conflicted", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Props, "conflicted", StringComparison.OrdinalIgnoreCase);
        }

        public SVNRevision(SVNUI svnUI, SVNManager svnManager) : base(svnUI, svnManager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            var cts = Interlocked.Exchange(ref _operationCts, null);
            if (cts != null)
                SVNShared.CancelAndDisposeLater(cts);

            GC.SuppressFinalize(this);
        }

        public void CancelOperation()
        {
            try
            {
                var cts = Volatile.Read(ref _operationCts);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
                LogWarning("Cancellation requested...");
            }
            catch (ObjectDisposedException) { }
        }

        private CancellationToken AttachOperationCts()
        {
            var newCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _operationCts, newCts);
            if (oldCts != null && !ReferenceEquals(oldCts, newCts))
                SVNShared.CancelAndDisposeLater(oldCts);
            return newCts.Token;
        }

        private void DetachOperationCts()
        {
            var cts = Interlocked.Exchange(ref _operationCts, null);
            if (cts != null)
                SVNShared.CancelAndDisposeLater(cts);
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
            if (Interlocked.Exchange(ref _ownsProcessing, 0) != 1) return;
            IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        // ========== LOGGING HELPERS ==========

        private void LogToRevisionPanel(string message, bool clearBefore = false)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (UnityMainThreadDispatcher.IsMainThread)
            {
                WriteRevisionPanel(message, clearBefore);
                return;
            }

            UnityMainThreadDispatcher.Enqueue(() => WriteRevisionPanel(message, clearBefore));
        }

        private void WriteRevisionPanel(string message, bool clearBefore)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            try
            {
                if (svnUI?.RevisionDisplayArea != null)
                {
                    if (clearBefore)
                        svnUI.RevisionDisplayArea.text = string.Empty;

                    string current = svnUI.RevisionDisplayArea.text ?? string.Empty;
                    var lines = new List<string>(current.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
                    lines.Add(EscapeForTMP(message));

                    if (lines.Count > MaxLogLines)
                        lines = lines.Skip(lines.Count - MaxLogLines).ToList();

                    svnUI.RevisionDisplayArea.text = string.Join("\n", lines) + "\n";
                }
                else
                {
                    SVNLogBridge.LogLine(EscapeForTMP(message), true);
                }
            }
            catch { }
        }

        private void ClearLogPanel() => LogToRevisionPanel(string.Empty, clearBefore: true);

        private void StartOperationTimer()
        {
            lock (_timerLock)
            {
                _operationStopwatch.Reset();
                _operationStopwatch.Start();
            }
        }

        private void StopOperationTimer()
        {
            lock (_timerLock)
            {
                _operationStopwatch.Stop();
            }
        }

        private string GetElapsedTime()
        {
            lock (_timerLock)
            {
                return _operationStopwatch.Elapsed.ToString(@"hh\:mm\:ss");
            }
        }

        private void LogHeader(string title)
        {
            LogToRevisionPanel("");
            LogToRevisionPanel("---------------------------------------------");
            LogToRevisionPanel($"  {title}");
            LogToRevisionPanel("---------------------------------------------");
        }

        private void LogStep(int step, int total, string msg) => LogToRevisionPanel($"[{step}/{total}] {msg}");
        private void LogDetail(string msg) => LogToRevisionPanel($"    >> {msg}");
        private void LogSuccess(string msg) => LogToRevisionPanel($"[OK] {msg}");
        private void LogWarning(string msg) => LogToRevisionPanel($"[WARN] {msg}");
        private void LogError(string msg) => LogToRevisionPanel($"[ERROR] {msg}");

        private void LogInfoBox(string[] lines)
        {
            LogToRevisionPanel("---------------------------------------------");
            foreach (var line in lines) LogToRevisionPanel($"  {line}");
            LogToRevisionPanel("---------------------------------------------");
        }

        private void LogCmd(string cmd) => LogToRevisionPanel($"    $ svn {cmd}");

        private void LogEnd(bool success = true)
        {
            LogToRevisionPanel("");
            LogToRevisionPanel("---------------------------------------------");
            LogToRevisionPanel(success ? "  OPERATION COMPLETED SUCCESSFULLY" : "  OPERATION FAILED");
            LogToRevisionPanel("---------------------------------------------");
            LogToRevisionPanel("");
        }

        // ========== BROWSE (file OR folder - one button) ==========

        private string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            return path.Replace('\\', '/').TrimEnd('/');
        }

        public void BrowsePath()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (TryBrowseRelative(folder: false, "Select File (Cancel to pick a Folder)", out string fileRel))
            {
                if (fileRel != null)
                    SetRevisionPathInput(fileRel, "file");
                return;
            }

            LogToRevisionPanel("[Browse] File dialog cancelled - opening Folder dialog...");

            if (TryBrowseRelative(folder: true, "Select Folder", out string folderRel))
            {
                if (folderRel != null)
                    SetRevisionPathInput(folderRel, "folder");
            }
            else
            {
                LogToRevisionPanel("[Browse] Both dialogs cancelled - nothing selected.");
            }
        }

        private bool TryBrowseRelative(bool folder, string title, out string relPath)
        {
            relPath = null;

            string root = svnManager?.WorkingDir ?? "";

            string[] paths = folder
                ? StandaloneFileBrowser.OpenFolderPanel(title, root, false)
                : StandaloneFileBrowser.OpenFilePanel(title, root, new[] { new ExtensionFilter("All Files", "*") }, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
                return false;

            string sel = NormalizePath(paths[0]);
            string normRoot = NormalizePath(root);

            if (string.IsNullOrEmpty(normRoot))
            {
                LogWarning("Working Directory is not set - storing absolute path.");
                relPath = sel;
                return true;
            }

            string resolved = ResolveRelativeInsideWorkingDir(sel);
            if (resolved == null)
            {
                LogError("Selected path is outside the Working Directory - path NOT stored.");
                return true;
            }

            relPath = resolved.Length == 0 ? "." : resolved;
            return true;
        }

        private void SetRevisionPathInput(string relPath, string type)
        {
            if (svnUI?.RevisionFilePathInput == null)
            {
                LogError("RevisionFilePathInput is not assigned in SVNUI.");
                return;
            }

            svnUI.RevisionFilePathInput.text = relPath;
            svnUI.RevisionFilePathInput.ForceLabelUpdate();
            LogSuccess($"Selected {type}: {relPath}");
        }

        // ========== PATH RESOLUTION ==========

        // Returns "" for the working copy root, a relative path with '/'
        // separators for anything inside it, and null for anything outside.
        // Relative input is normalized through GetFullPath, so "../" and
        // "trunk/../../" cannot escape the working copy.
        private string ResolveRelativeInsideWorkingDir(string pathFromInput)
        {
            if (string.IsNullOrWhiteSpace(pathFromInput)) return null;

            string workingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir)) return null;

            string p = pathFromInput.Replace('\\', '/').Trim();
            if (p.Length == 0) return null;
            if (p == ".") return "";

            try
            {
                string root = Path.GetFullPath(workingDir).Replace('\\', '/').TrimEnd('/');
                string abs = Path.IsPathRooted(p)
                    ? Path.GetFullPath(p).Replace('\\', '/').TrimEnd('/')
                    : Path.GetFullPath(Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar)))
                          .Replace('\\', '/').TrimEnd('/');

                if (abs.Equals(root, StringComparison.OrdinalIgnoreCase))
                    return "";

                if (abs.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                    return abs.Substring(root.Length + 1);

                return null;
            }
            catch
            {
                return null;
            }
        }

        private string ToAbsolutePath(string workingDir, string cleanRelPath)
        {
            if (string.IsNullOrEmpty(cleanRelPath))
                return Path.GetFullPath(workingDir);

            return Path.GetFullPath(Path.Combine(
                workingDir,
                cleanRelPath.Replace('/', Path.DirectorySeparatorChar)));
        }

        // ========== REVISION VALIDATION ==========

        // Accepts "150", "r150" and optionally "HEAD". Rejects 0, negatives
        // and anything that could smuggle extra arguments into a command.
        private static bool TryParseRevisionArg(string raw, bool allowHead, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string value = raw.Trim();

            if (allowHead && value.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "HEAD";
                return true;
            }

            if (value.Length > 1 &&
                (value[0] == 'r' || value[0] == 'R') &&
                char.IsDigit(value[1]))
            {
                value = value.Substring(1);
            }

            for (int i = 0; i < value.Length; i++)
            {
                if (!char.IsDigit(value[i]))
                    return false;
            }

            if (!long.TryParse(value, out long rev) || rev <= 0)
                return false;

            normalized = rev.ToString();
            return true;
        }

        private static string RevisionDisplay(string normalizedRev)
        {
            return normalizedRev == "HEAD" ? "HEAD" : $"r{normalizedRev}";
        }

        private static bool IsValidDiffRevision(string raw, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string value = raw.Trim();
            string upper = value.ToUpperInvariant();
            if (upper == "HEAD" || upper == "BASE" || upper == "PREV" || upper == "COMMITTED")
            {
                normalized = upper;
                return true;
            }

            return TryParseRevisionArg(value, allowHead: false, out normalized);
        }

        // ========== URL / ARGUMENT HELPERS ==========

        private async Task<string> GetBranchUrlAsync(string workingDir, CancellationToken token)
        {
            var (output, error, exitCode) = await SvnRunner.RunDetailedAsync(
                "info --show-item url", workingDir, retryOnLock: true, throwOnError: false, token).ConfigureAwait(false);

            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                throw new Exception($"Cannot resolve branch URL (svn info, exit {exitCode}): {(error ?? "").Trim()}");

            return output.Trim();
        }

        // branchUrl comes from svn info and is already URL-encoded.
        // Only the appended relative path needs per-segment encoding,
        // so spaces, '#', '%' and '@' in file names stay safe.
        private static string BuildRepoUrl(string branchUrl, string cleanRelPath)
        {
            string root = (branchUrl ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(cleanRelPath))
                return root;

            string[] segments = cleanRelPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
                segments[i] = Uri.EscapeDataString(segments[i]);

            return root + "/" + string.Join("/", segments);
        }

        private static string QuoteSvnArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            string escaped = SVNShared.EscapeSvnArg(value);
            if (escaped.StartsWith("\"") && escaped.EndsWith("\"") && escaped.Length >= 2)
                return escaped;
            return $"\"{escaped}\"";
        }

        // ========== STATUS (XML) ==========

        private async Task<(List<SvnStatusEntry> entries, string error)> GetStatusEntriesAsync(
            string workingDir, string absPath, bool recursive, CancellationToken token)
        {
            string depth = recursive ? "infinity" : "empty";
            string args = $"status --xml --depth {depth} {QuoteSvnArg(absPath)}";

            var (output, error, exitCode) = await SvnRunner.RunDetailedAsync(
                args, workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);

            if (exitCode != 0)
                return (null, ExtractSvnError(error));

            var entries = new List<SvnStatusEntry>();
            if (string.IsNullOrWhiteSpace(output))
                return (entries, null);

            try
            {
                var doc = XDocument.Parse(output);
                foreach (var entry in doc.Descendants("entry"))
                {
                    var wcStatus = entry.Element("wc-status");
                    entries.Add(new SvnStatusEntry
                    {
                        Path = (string)entry.Attribute("path") ?? "",
                        Item = (string)wcStatus?.Attribute("item") ?? "",
                        Props = (string)wcStatus?.Attribute("props") ?? "",
                        TreeConflicted =
                            string.Equals((string)wcStatus?.Attribute("tree-conflicted"),
                                "true", StringComparison.OrdinalIgnoreCase)
                    });
                }
            }
            catch (Exception ex)
            {
                return (null, $"Cannot parse svn status XML: {ex.Message}");
            }

            return (entries, null);
        }

        private static SvnStatusEntry FindStatusEntry(List<SvnStatusEntry> entries, string absPath)
        {
            if (entries == null) return null;

            string target = (absPath ?? "").Replace('\\', '/').TrimEnd('/');
            foreach (var entry in entries)
            {
                string p = (entry.Path ?? "").Replace('\\', '/').TrimEnd('/');
                if (p.Equals(target, StringComparison.OrdinalIgnoreCase))
                    return entry;
            }

            return null;
        }

        // ========== FILE HELPERS ==========

        private static string MakeTempSiblingPath(string targetPath, string marker)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(targetPath));
            string name = Path.GetFileName(targetPath);
            return Path.Combine(dir, $".{name}.{marker}-{Guid.NewGuid():N}.tmp");
        }

        // Moves a fully downloaded temp file over the target. The original
        // file is touched only after the download already succeeded.
        private static void ReplaceFileWithTemp(string tempPath, string targetPath)
        {
            bool wasReadOnly = false;
            if (File.Exists(targetPath))
            {
                wasReadOnly = (File.GetAttributes(targetPath) & FileAttributes.ReadOnly) != 0;
                if (wasReadOnly)
                    File.SetAttributes(targetPath, File.GetAttributes(targetPath) & ~FileAttributes.ReadOnly);

                File.Replace(tempPath, targetPath, null);
            }
            else
            {
                File.Move(tempPath, targetPath);
            }

            if (wasReadOnly)
                File.SetAttributes(targetPath, File.GetAttributes(targetPath) | FileAttributes.ReadOnly);
        }

        private static void DeleteFileQuiet(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static void DeleteTempDirectoryQuiet(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
                if (path.IndexOf(".svnexport-", StringComparison.OrdinalIgnoreCase) < 0) return;
                Directory.Delete(path, recursive: true);
            }
            catch { }
        }

        private static long CalculateFolderSize(string path)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return 0;

            long size = 0;
            try
            {
                var dirInfo = new DirectoryInfo(path);
                foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { size += file.Length; }
                    catch { }
                }
            }
            catch { }

            return size;
        }

        private static string FormatFileSize(long bytes)
        {
            if (bytes <= 0) return "0 B";
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:F2} KB";
            return $"{bytes} B";
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private static string ExtractSvnError(string rawError)
        {
            if (string.IsNullOrWhiteSpace(rawError)) return "";
            int idx = rawError.IndexOf("svn:", StringComparison.Ordinal);
            return (idx >= 0 ? rawError.Substring(idx) : rawError).Trim();
        }

        private static long? TryGetFirstRevisionFromLog(string logOutput)
        {
            foreach (var raw in logOutput.Split('\n'))
            {
                string line = raw.TrimStart();
                if (line.Length > 1 && line[0] == 'r' && char.IsDigit(line[1]))
                {
                    int end = 1;
                    while (end < line.Length && char.IsDigit(line[end])) end++;
                    if (long.TryParse(line.Substring(1, end - 1), out long r))
                        return r;
                }
            }
            return null;
        }

        // Waits for a delegated module operation. Polling starts immediately,
        // without the old fixed delay that could miss a fast operation and
        // then read the previous operation's success flag.
        private async Task<bool> WaitForModuleAsync(Func<bool> isProcessing, Func<bool> succeeded)
        {
            bool observedProcessing = false;
            int waitedMs = 0;

            while (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
            {
                if (isProcessing())
                {
                    observedProcessing = true;
                }
                else if (observedProcessing || waitedMs >= 2000)
                {
                    break;
                }

                await Task.Delay(250).ConfigureAwait(false);
                waitedMs += 250;

                if (waitedMs % 10000 == 0)
                    LogToRevisionPanel($"Operation still in progress... {waitedMs / 1000}s elapsed");
            }

            return succeeded();
        }

        // ========== UPDATE TO REVISION ==========

        public async void UpdateToRevisionButton()
        {
            try
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                if (IsProcessing)
                {
                    LogWarning("Another operation is currently in progress. Please wait...");
                    return;
                }

                if (svnUI?.UpdateRevisionInput == null)
                {
                    LogError("UpdateRevisionInput is not assigned in the SVNUI Inspector.");
                    return;
                }

                string rawRev = svnUI.UpdateRevisionInput.text?.Trim();
                bool toHead = string.IsNullOrWhiteSpace(rawRev) ||
                              rawRev.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

                string rev = null;
                if (!toHead && !TryParseRevisionArg(rawRev, allowHead: false, out rev))
                {
                    ClearLogPanel();
                    LogHeader("INVALID REVISION");
                    LogError($"Invalid format: \"{rawRev}\". Enter a positive number (e.g. 150) or leave empty for HEAD.");
                    LogEnd(false);
                    return;
                }

                var updateModule = svnManager?.GetModule<SVNUpdate>();
                if (updateModule == null)
                {
                    ClearLogPanel();
                    LogHeader("UPDATE ERROR");
                    LogError("SVNUpdate module is not available.");
                    LogEnd(false);
                    return;
                }

                if (toHead)
                {
                    ClearLogPanel();
                    LogHeader("UPDATE TO HEAD");
                    LogStep(1, 1, "No revision specified. Executing standard update to HEAD...");
                    updateModule.Update();
                    LogSuccess("Update to HEAD initiated. Monitoring progress...");
                    _ = MonitorUpdateCompletionAsync("HEAD", updateModule);
                    return;
                }

                float now = Time.time;
                float timeSinceLastClick = now - _lastUpdateToRevClickTime;

                if (timeSinceLastClick >= DoubleClickThreshold || _pendingRevision != rev)
                {
                    _lastUpdateToRevClickTime = now;
                    _pendingRevision = rev;
                    ClearLogPanel();
                    LogHeader($"CONFIRMATION REQUIRED - UPDATE r{rev}");
                    LogWarning($"Files will be overwritten to match revision r{rev}.");
                    LogDetail("Click UPDATE button ONE MORE TIME within 5 seconds to execute.");
                    return;
                }

                _pendingRevision = null;

                if (!TryEnterProcessing())
                {
                    LogWarning("Another operation is running. Please wait...");
                    return;
                }

                try
                {
                    var dirty = await svnManager.GetWorkingCopyDirtyStateAsync(svnManager.WorkingDir).ConfigureAwait(false);
                    if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                    if (dirty.IsBlockingDirty)
                    {
                        ClearLogPanel();
                        LogHeader($"UPDATE TO REVISION r{rev} ABORTED");
                        LogWarning("Cannot update - uncommitted versioned changes present.");
                        if (dirty.ConflictedCount > 0)
                            LogDetail($"Conflicts: {dirty.ConflictedCount}");
                        LogInfoBox(new[]
                        {
                            "Options:",
                            "  1. Commit your changes first",
                            "  2. Use Revert All to discard them"
                        });
                        LogEnd(false);
                        return;
                    }

                    ClearLogPanel();
                    LogHeader($"UPDATE TO REVISION r{rev}");
                    if (dirty.UnversionedCount > 0)
                        LogDetail($"{dirty.UnversionedCount} unversioned file(s) will be left untouched.");

                    LogStep(1, 2, $"Starting update to r{rev}...");
                    LogDetail("Delegating task to SVNUpdate engine...");
                    updateModule.UpdateToRevision(rev);

                    LogStep(2, 2, "Task handed over. Background monitor running...");
                    _ = MonitorUpdateCompletionAsync($"r{rev}", updateModule);
                }
                finally
                {
                    ExitProcessing();
                }
            }
            catch (Exception ex)
            {
                LogError($"[Update To Revision Error] {ex.Message}");
                LogEnd(false);
            }
        }

        private async Task MonitorUpdateCompletionAsync(string revision, SVNUpdate updateModule)
        {
            try
            {
                bool success = await WaitForModuleAsync(
                    () => updateModule?.IsProcessing ?? false,
                    () => svnManager?.LastUpdateSucceeded ?? false).ConfigureAwait(false);

                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                LogToRevisionPanel("");
                LogToRevisionPanel(success
                    ? $"UPDATE TO {revision} COMPLETE"
                    : $"UPDATE TO {revision} FAILED");
                LogToRevisionPanel("");
                LogToRevisionPanel(success
                    ? "  Working copy is synchronized."
                    : "  Update did not complete. Check the SVN output panel for the full report.");
                LogToRevisionPanel("");
                LogEnd(success);

                if (svnManager != null)
                {
                    LogToRevisionPanel("  Refreshing working copy status...");
                    try
                    {
                        await svnManager.RefreshStatus().ConfigureAwait(false);
                        LogToRevisionPanel("  Status refreshed.");
                    }
                    catch (Exception ex)
                    {
                        LogWarning($"Status refresh failed: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                LogError($"Update monitor error: {ex.Message}");
                LogEnd(false);
            }
        }

        // ========== REVERT COMMITS ==========

        public async void RevertCommitsButton()
        {
            try { await RevertCommitsFromInputAsync(); }
            catch (Exception ex) { LogError($"[Revert Error] {ex.Message}"); LogEnd(false); }
        }

        private async Task RevertCommitsFromInputAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (svnUI?.UpdateRevisionInput == null)
            {
                LogError("[Revert] Revision input field is not assigned in the UI.");
                return;
            }

            string inputText = svnUI.UpdateRevisionInput.text?.Trim();
            if (string.IsNullOrWhiteSpace(inputText))
            {
                ClearLogPanel();
                LogHeader("REVERT COMMITS - NO INPUT");
                LogWarning("Please enter revision numbers (e.g. 150, 148:150, 155).");
                LogEnd(false);
                return;
            }

            if (!SvnRevisionRangeParser.TryParse(inputText, out var revisionItems, out var invalidTokens))
            {
                ClearLogPanel();
                LogHeader("REVERT COMMITS - INVALID INPUT");
                if (invalidTokens.Count > 0)
                    LogError($"Invalid token(s): {string.Join(", ", invalidTokens)}");
                else
                    LogWarning("No valid revision numbers entered.");
                LogDetail("Nothing was reverted. Fix the input and try again.");
                LogEnd(false);
                return;
            }

            var cleanRevs = new List<string>();
            foreach (var item in revisionItems)
            {
                cleanRevs.Add(item.IsRange
                    ? $"r{item.Start}:r{item.End}"
                    : $"r{item.Start}");
            }

            string revListString = cleanRevs.Count == 1
                ? $"revision {cleanRevs[0]}"
                : $"revisions: {string.Join(", ", cleanRevs)}";
            string confirmKey = string.Join(",", cleanRevs);

            float timeSinceLastClick = Time.time - _lastRevertClickTime;
            if (timeSinceLastClick >= DoubleClickThreshold || _pendingRevertInput != confirmKey)
            {
                _lastRevertClickTime = Time.time;
                _pendingRevertInput = confirmKey;

                ClearLogPanel();
                LogHeader("CONFIRMATION REQUIRED - REVERT COMMITS");
                LogWarning($"About to undo: {revListString}");
                LogDetail("This will modify your working copy (reverse merge).");
                LogDetail("Click REVERT COMMITS button ONE MORE TIME within 5 seconds to confirm.");
                return;
            }

            _pendingRevertInput = null;

            if (!TryEnterProcessing())
            {
                LogWarning("Another operation is running. Please wait...");
                return;
            }

            CancellationToken token = AttachOperationCts();
            ClearLogPanel();
            LogHeader($"REVERT COMMITS - {revListString}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("[Revert] Working directory path is missing or invalid.");
                    LogElapsedAndEnd(false);
                    return;
                }

                int totalSteps = revisionItems.Count + 3;
                int step = 1;

                LogStep(step++, totalSteps, "Checking working copy state...");
                var dirty = await svnManager.GetWorkingCopyDirtyStateAsync(workingDir).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (dirty.IsBlockingDirty)
                {
                    LogError("Cannot revert commits on a dirty working copy.");
                    if (dirty.ConflictedCount > 0)
                        LogDetail($"Conflicts: {dirty.ConflictedCount}");
                    LogInfoBox(new[]
                    {
                        "Options:",
                        "  1. Commit your changes first",
                        "  2. Use Revert All to discard them",
                        "Then run REVERT COMMITS again."
                    });
                    LogElapsedAndEnd(false);
                    return;
                }

                if (dirty.UnversionedCount > 0)
                    LogDetail($"{dirty.UnversionedCount} unversioned file(s) will be left untouched.");

                LogStep(step++, totalSteps, "Resolving repository URL...");
                string repoUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                LogDetail($"Source Target: {repoUrl}");

                // No pre-update to HEAD: it would silently move the whole
                // working copy and could merge into local changes. Reverse
                // merge runs on the current state, newest revision first.
                var orderedItems = revisionItems
                    .OrderByDescending(i => i.End)
                    .ToList();

                bool anyEffect = false;
                bool hasConflicts = false;
                bool failed = false;

                foreach (var item in orderedItems)
                {
                    token.ThrowIfCancellationRequested();

                    string itemLabel = item.IsRange
                        ? $"r{item.Start}:r{item.End}"
                        : $"r{item.Start}";
                    string revArg = item.IsRange
                        ? $"-r {item.End}:{item.Start - 1}"
                        : $"-c -{item.Start}";

                    LogStep(step++, totalSteps, $"Reverse merging {itemLabel}...");
                    string args = $"merge {revArg} {QuoteSvnArg(repoUrl)} . --non-interactive --accept postpone";
                    LogCmd(args);

                    var (mergeOut, mergeErr, mergeExit) = await SvnRunner.RunDetailedAsync(
                        args, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);

                    if (mergeExit != 0)
                    {
                        LogError($"Reverse merge of {itemLabel} failed (exit code {mergeExit}).");
                        if (!string.IsNullOrWhiteSpace(mergeErr))
                            LogDetail(ExtractSvnError(mergeErr));
                        if ((mergeErr ?? "").Contains("E1950") ||
                            (mergeErr ?? "").IndexOf("ancestry", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            LogWarning("Tip: Target revision may not share ancestry with this working copy.");
                        }
                        failed = true;
                        break;
                    }

                    if (MergeOutputHasConflicts(mergeOut, mergeErr))
                    {
                        hasConflicts = true;
                        anyEffect = true;
                        LogError($"Reverting {itemLabel} produced merge conflicts!");
                        LogDetail("Remaining revisions were NOT attempted.");
                        LogDetail("Use the Resolve panel to fix conflicts manually, then commit.");
                        break;
                    }

                    string output = (mergeOut ?? "").Trim();
                    if (output.Length == 0 ||
                        output.IndexOf("No changes", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        output.IndexOf("Already merged", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        LogWarning($"{itemLabel} has no effect on the current working copy.");
                    }
                    else
                    {
                        anyEffect = true;
                        LogSuccess($"Reverse merge successful for {itemLabel}.");
                    }
                }

                LogStep(step, totalSteps, "Refreshing working copy status...");
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);
                LogDetail("Status refresh complete.");

                if (!failed && !hasConflicts)
                {
                    var statusModule = svnManager?.GetModule<SVNStatus>();
                    var data = statusModule?.GetCurrentData();
                    if (data != null)
                    {
                        int CountStatus(params string[] statuses) =>
                            data.Count(e => statuses.Contains(e.Status));

                        int deletedCount = CountStatus("D", "!");
                        int modifiedCount = CountStatus("M");
                        int addedCount = CountStatus("A");
                        int replacedCount = CountStatus("R");
                        int conflictedCount = CountStatus("C");

                        if (deletedCount + modifiedCount + addedCount + replacedCount + conflictedCount > 0)
                        {
                            LogDetail("Working copy file status after revert:");
                            if (deletedCount > 0) LogDetail($"   Deleted:    {deletedCount} file(s)");
                            if (modifiedCount > 0) LogDetail($"   Modified:   {modifiedCount} file(s)");
                            if (addedCount > 0) LogDetail($"   Added:      {addedCount} file(s)");
                            if (replacedCount > 0) LogDetail($"   Replaced:   {replacedCount} file(s)");
                            if (conflictedCount > 0) LogDetail($"   Conflicted: {conflictedCount} file(s)");
                        }
                    }

                    if (anyEffect)
                    {
                        LogInfoBox(new[]
                        {
                            "NEXT STEP REQUIRED: Commit changes to finalize revert",
                            "Do NOT click \"Revert All\"!",
                            "It will undo this reverse merge and bring bad code back.",
                            "Use 'Commit All' to submit the undone state to repo."
                        });
                    }
                    else
                    {
                        LogWarning("Nothing changed. The revisions were already reverted or do not apply here.");
                    }
                }

                LogElapsedAndEnd(!failed && !hasConflicts);
            }
            catch (OperationCanceledException)
            {
                LogWarning("[Revert] Task was cancelled by user.");
                LogElapsedAndEnd(false);
            }
            catch (Exception ex)
            {
                LogError($"[Revert Error] {ex.Message}");
                if (ex.Message.Contains("E1950") ||
                    ex.Message.IndexOf("ancestry", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    LogWarning("Tip: Target revision may not share ancestry with this working copy.");
                }
                LogElapsedAndEnd(false);
            }
            finally
            {
                DetachOperationCts();
                ExitProcessing();
            }
        }

        private void LogElapsedAndEnd(bool success)
        {
            StopOperationTimer();
            LogDetail($"Elapsed time: {GetElapsedTime()}");
            LogEnd(success);
        }

        private static bool MergeOutputHasConflicts(string output, string error)
        {
            foreach (string text in new[] { output, error })
            {
                if (string.IsNullOrEmpty(text)) continue;

                foreach (string rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = rawLine.TrimEnd();

                    int conflictsIdx = line.IndexOf("conflicts:", StringComparison.OrdinalIgnoreCase);
                    if (conflictsIdx >= 0)
                    {
                        string tail = line.Substring(conflictsIdx + "conflicts:".Length).Trim();
                        int end = 0;
                        while (end < tail.Length && char.IsDigit(tail[end])) end++;
                        if (end > 0 && long.TryParse(tail.Substring(0, end), out long count) && count > 0)
                            return true;
                        continue;
                    }

                    // Merge notification columns: action, property, tree.
                    if (line.Length > 3 &&
                        (line[0] == 'C' || line[1] == 'C' || line[2] == 'C') &&
                        line.Substring(0, 3).IndexOfAny(new[] { 'A', 'D', 'U', 'G', 'E', 'R' }) < 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // ========== EXPORT REVISION ==========

        public async void ExportRevisionButton()
        {
            try { await ExportRevisionFromInputAsync(); }
            catch (Exception ex) { LogError($"[Export Error] {ex.Message}"); LogEnd(false); }
        }

        private async Task ExportRevisionFromInputAsync()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Another operation is currently in progress. Please wait...");
                return;
            }

            if (svnUI?.UpdateRevisionInput == null)
            {
                LogError("UpdateRevisionInput is not assigned in the UI.");
                return;
            }

            string rawRev = svnUI.UpdateRevisionInput.text?.Trim();
            if (string.IsNullOrWhiteSpace(rawRev))
            {
                ClearLogPanel();
                LogHeader("EXPORT REVISION - NO INPUT");
                LogWarning("Please enter a valid revision number to export.");
                LogEnd(false);
                return;
            }

            if (!TryParseRevisionArg(rawRev, allowHead: false, out string rev))
            {
                ClearLogPanel();
                LogHeader("EXPORT REVISION - INVALID FORMAT");
                LogError("Invalid revision format. Enter a positive number only (e.g. 150).");
                LogEnd(false);
                return;
            }

            var externalModule = svnManager?.GetModule<SVNExternal>();
            if (externalModule == null)
            {
                ClearLogPanel();
                LogHeader("EXPORT REVISION ERROR");
                LogError("SVNExternal module missing from SVNManager setup.");
                LogEnd(false);
                return;
            }

            if (!TryEnterProcessing())
            {
                LogWarning("Another operation is running. Please wait...");
                return;
            }

            ClearLogPanel();
            LogHeader($"EXPORT REVISION r{rev}");
            LogStep(1, 2, "Initializing export task...");
            LogDetail("Handing execution over to SVNExternal module.");
            StartOperationTimer();

            try
            {
                externalModule.ExportRevision(rev);

                bool success = await WaitForModuleAsync(
                    () => externalModule?.IsProcessing ?? false,
                    () => externalModule.LastExportSucceeded).ConfigureAwait(false);

                LogStep(2, 2, "Export process finished.");

                if (success)
                {
                    LogSuccess($"Export operation for r{rev} completed.");
                    LogDetail("Check export destination folder for output.");
                }
                else
                {
                    LogError($"Export operation for r{rev} failed - see SVN output log for details.");
                }

                LogElapsedAndEnd(success);
            }
            catch (Exception ex)
            {
                LogError($"[Export Error] {ex.Message}");
                LogElapsedAndEnd(false);
            }
            finally
            {
                ExitProcessing();
            }
        }

        // ========== RESTORE / EXTRACT SHARED VALIDATION ==========

        private bool TryPrepareFileOperation(
            string operationName,
            string relativeFilePath,
            string revision,
            out string cleanPath,
            out string rev)
        {
            cleanPath = null;
            rev = null;

            if (!TryParseRevisionArg(revision, allowHead: true, out rev))
            {
                ClearLogPanel();
                LogHeader($"{operationName} - INVALID REVISION");
                LogError($"Invalid revision: \"{revision}\". Enter a positive number or HEAD.");
                LogEnd(false);
                return false;
            }

            cleanPath = ResolveRelativeInsideWorkingDir(relativeFilePath);
            if (cleanPath == null)
            {
                ClearLogPanel();
                LogHeader($"{operationName} - INVALID PATH");
                LogError("Path is outside the working copy or invalid.");
                LogDetail($"WorkingDir: {svnManager?.WorkingDir}");
                LogDetail($"Input:      {relativeFilePath}");
                LogEnd(false);
                return false;
            }

            if (cleanPath.Length == 0)
            {
                ClearLogPanel();
                LogHeader($"{operationName} - INVALID PATH");
                LogError("Path points to the working copy root - a FILE path is required.");
                LogEnd(false);
                return false;
            }

            string workingDir = svnManager?.WorkingDir;
            if (!string.IsNullOrEmpty(workingDir))
            {
                string absTarget = ToAbsolutePath(workingDir, cleanPath);
                if (Directory.Exists(absTarget) && !File.Exists(absTarget))
                {
                    ClearLogPanel();
                    LogHeader($"{operationName} - TARGET IS A FOLDER");
                    LogError($"{operationName} works on FILES only. The selected path is a folder.");
                    LogInfoBox(new[]
                    {
                        "For folders use:",
                        "  - EXTRACT FOLDER      (standalone snapshot of a revision)",
                        "  - UPDATE TO REVISION  (whole working copy)"
                    });
                    LogEnd(false);
                    return false;
                }
            }

            return true;
        }

        private async Task<(bool ok, string error)> CheckRepoFileKindAsync(
            string workingDir, string fullUrl, string rev, CancellationToken token)
        {
            string args = $"info --show-item kind -r {rev} {QuoteSvnArg(fullUrl)}";
            var (output, error, exitCode) = await SvnRunner.RunDetailedAsync(
                args, workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);

            if (exitCode != 0)
                return (false, ExtractSvnError(error));

            string kind = (output ?? "").Trim();
            if (!kind.Equals("file", StringComparison.OrdinalIgnoreCase))
                return (false, $"Path is a '{kind}' at {RevisionDisplay(rev)}, not a file. Use EXTRACT FOLDER for folders.");

            return (true, null);
        }

        // ========== RESTORE SINGLE FILE ==========

        public async Task RestoreSingleFileAsync(string relativeFilePath, string revision)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Processing busy. Cannot restore file right now.");
                return;
            }

            if (!TryPrepareFileOperation("RESTORE FILE", relativeFilePath, revision,
                    out string cleanPath, out string rev))
                return;

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            string tempPath = null;
            ClearLogPanel();
            LogHeader($"RESTORE FILE - {cleanPath} @ {RevisionDisplay(rev)}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("Working directory is not set.");
                    LogElapsedAndEnd(false);
                    return;
                }

                LogStep(1, 4, "Resolving target branch URL...");
                string branchUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                string fullUrl = BuildRepoUrl(branchUrl, cleanPath);
                LogDetail($"URL: {fullUrl}");

                string fullDiskPath = ToAbsolutePath(workingDir, cleanPath);
                bool existedBefore = File.Exists(fullDiskPath);
                LogDetail($"Local path: {fullDiskPath}");
                LogDetail($"Target state: {(existedBefore ? "Will overwrite existing local file" : "Will create new file")}");

                var (entries, statusError) = await GetStatusEntriesAsync(
                    workingDir, fullDiskPath, recursive: false, token).ConfigureAwait(false);
                var entry = FindStatusEntry(entries, fullDiskPath);
                string item = entry?.Item ?? "";

                if (statusError != null)
                    LogDetail($"Status pre-check note: {statusError}");

                if (entry != null && entry.IsConflicted)
                {
                    LogError("File is conflicted. Resolve the conflict first, then restore.");
                    LogElapsedAndEnd(false);
                    return;
                }

                if (item.Equals("obstructed", StringComparison.OrdinalIgnoreCase) ||
                    item.Equals("incomplete", StringComparison.OrdinalIgnoreCase))
                {
                    LogError($"File status is '{item}'. Fix the working copy state first (Update or Cleanup).");
                    LogElapsedAndEnd(false);
                    return;
                }

                bool scheduledDeleteOrMissing =
                    item.Equals("deleted", StringComparison.OrdinalIgnoreCase) ||
                    item.Equals("missing", StringComparison.OrdinalIgnoreCase);
                bool scheduledAdd =
                    item.Equals("added", StringComparison.OrdinalIgnoreCase);
                bool unversioned =
                    entry == null ||
                    item.Equals("unversioned", StringComparison.OrdinalIgnoreCase) ||
                    item.Equals("none", StringComparison.OrdinalIgnoreCase);

                if (scheduledDeleteOrMissing)
                    LogDetail($"File status is '{item}'. The scheduled deletion will be reverted before writing the restored content.");
                else if (scheduledAdd)
                    LogDetail("File is scheduled for addition. It will stay 'A' with the restored content.");
                else if (unversioned)
                    LogDetail("File is not versioned here. After restore it will be '?' and will need Add + Commit.");

                LogStep(2, 4, $"Verifying file exists at {RevisionDisplay(rev)}...");
                var (kindOk, kindError) = await CheckRepoFileKindAsync(
                    workingDir, fullUrl, rev, token).ConfigureAwait(false);
                if (!kindOk)
                {
                    LogError($"Cannot restore: {kindError}");
                    LogDetail("The local file was NOT touched.");
                    LogElapsedAndEnd(false);
                    return;
                }

                string destDir = Path.GetDirectoryName(fullDiskPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    Directory.CreateDirectory(destDir);

                token.ThrowIfCancellationRequested();

                LogStep(3, 4, "Fetching file content from revision (svn cat)...");
                string args = $"cat -r {rev} {QuoteSvnArg(fullUrl)}";
                LogCmd(args);

                tempPath = MakeTempSiblingPath(fullDiskPath, "svnrestore");
                var (exitCode, error) = await SvnRunner.RunToFileAsync(
                    args, workingDir, tempPath, token).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    LogError($"Restore action failed (Exit Code {exitCode}).");
                    if (!string.IsNullOrWhiteSpace(error))
                        LogDetail(ExtractSvnError(error));
                    if (error?.Contains("E200009") == true)
                        LogWarning($"File path may not exist in specified revision {RevisionDisplay(rev)}");
                    LogDetail("The local file was NOT touched.");
                    LogElapsedAndEnd(false);
                    return;
                }

                if (scheduledDeleteOrMissing)
                {
                    string revertArgs = $"revert --depth empty {QuoteSvnArg(fullDiskPath)}";
                    LogCmd(revertArgs);
                    var (revOut, revErr, revExit) = await SvnRunner.RunDetailedAsync(
                        revertArgs, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);

                    if (revExit != 0)
                    {
                        LogError($"Cannot clear scheduled deletion (exit {revExit}): {ExtractSvnError(revErr)}");
                        LogDetail("If a parent folder is also deleted, revert the parent folder first.");
                        LogElapsedAndEnd(false);
                        return;
                    }
                }

                ReplaceFileWithTemp(tempPath, fullDiskPath);
                tempPath = null;

                long fileSize = 0;
                try { fileSize = new FileInfo(fullDiskPath).Length; } catch { }

                LogStep(4, 4, "Synchronizing SVN workspace status...");
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);

                LogSuccess($"File successfully restored: {cleanPath} ({RevisionDisplay(rev)})");
                LogDetail($"Extracted file size: {FormatFileSize(fileSize)}");
                LogInfoBox(new[]
                {
                    unversioned
                        ? "ACTION REQUIRED: Add the file, then Commit to write this restored version into the repository."
                        : "ACTION REQUIRED: Use Commit to write this restored version into the repository."
                });
                LogElapsedAndEnd(true);
            }
            catch (OperationCanceledException)
            {
                LogWarning("[Restore File] Cancelled. The local file was NOT touched.");
                LogElapsedAndEnd(false);
            }
            catch (Exception ex)
            {
                LogError($"[Restore File Error] {ex.Message}");
                LogElapsedAndEnd(false);
            }
            finally
            {
                DeleteFileQuiet(tempPath);
                DetachOperationCts();
                ExitProcessing();
            }
        }

        // ========== EXTRACT SINGLE FILE ==========

        public async Task ExtractSingleFileToAsync(string relativeFilePath, string revision, string destinationPath)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Processing busy. Cannot extract file right now.");
                return;
            }

            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                ClearLogPanel();
                LogHeader("EXTRACT FILE - NO DESTINATION");
                LogError("Destination path is empty.");
                LogEnd(false);
                return;
            }

            if (Directory.Exists(destinationPath))
            {
                ClearLogPanel();
                LogHeader("EXTRACT FILE - DESTINATION IS A FOLDER");
                LogError("Destination must be a file path, not an existing folder.");
                LogDetail($"Destination: {destinationPath}");
                LogEnd(false);
                return;
            }

            if (!TryPrepareFileOperation("EXTRACT FILE", relativeFilePath, revision,
                    out string cleanPath, out string rev))
                return;

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            string tempPath = null;
            ClearLogPanel();
            LogHeader($"EXTRACT FILE - {cleanPath} @ {RevisionDisplay(rev)}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("Working directory is not set.");
                    LogElapsedAndEnd(false);
                    return;
                }

                LogStep(1, 3, "Resolving target branch URL...");
                string branchUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                string fullUrl = BuildRepoUrl(branchUrl, cleanPath);
                string destFullPath = Path.GetFullPath(destinationPath);
                LogDetail($"URL: {fullUrl}");
                LogDetail($"Export Dest: {destFullPath}");

                var (kindOk, kindError) = await CheckRepoFileKindAsync(
                    workingDir, fullUrl, rev, token).ConfigureAwait(false);
                if (!kindOk)
                {
                    LogError($"Cannot extract: {kindError}");
                    LogDetail("The destination file was NOT touched.");
                    LogElapsedAndEnd(false);
                    return;
                }

                string destDir = Path.GetDirectoryName(destFullPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    Directory.CreateDirectory(destDir);

                if (File.Exists(destFullPath))
                    LogWarning("Destination file exists and will be overwritten after a successful download.");

                token.ThrowIfCancellationRequested();

                LogStep(2, 3, "Downloading requested file version (svn cat)...");
                string args = $"cat -r {rev} {QuoteSvnArg(fullUrl)}";
                LogCmd(args);

                tempPath = MakeTempSiblingPath(destFullPath, "svnextract");
                var (exitCode, error) = await SvnRunner.RunToFileAsync(
                    args, workingDir, tempPath, token).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    LogError($"Extract action failed (Exit code {exitCode}).");
                    if (!string.IsNullOrWhiteSpace(error))
                        LogDetail(ExtractSvnError(error));
                    if (error?.Contains("E200009") == true)
                        LogWarning($"File path may not exist in specified revision {RevisionDisplay(rev)}");
                    LogDetail("The destination file was NOT touched.");
                    LogElapsedAndEnd(false);
                    return;
                }

                ReplaceFileWithTemp(tempPath, destFullPath);
                tempPath = null;

                long fileSize = 0;
                try { fileSize = new FileInfo(destFullPath).Length; } catch { }

                LogStep(3, 3, "Extraction finished.");
                LogSuccess($"File successfully extracted to: {destFullPath}");
                LogDetail($"Saved Size: {FormatFileSize(fileSize)}");
                LogDetail("Note: Standalone copy extracted. SVN status and local working copy are unmodified.");
                LogElapsedAndEnd(true);
            }
            catch (OperationCanceledException)
            {
                LogWarning("[Extract File] Cancelled. The destination file was NOT touched.");
                LogElapsedAndEnd(false);
            }
            catch (Exception ex)
            {
                LogError($"[Extract File Error] {ex.Message}");
                LogElapsedAndEnd(false);
            }
            finally
            {
                DeleteFileQuiet(tempPath);
                DetachOperationCts();
                ExitProcessing();
            }
        }

        // ========== EXTRACT FOLDER ==========

        public async Task ExtractFolderToAsync(string relativeFolderPath, string revision, string targetLocalPath)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Processing busy. Cannot extract folder right now.");
                return;
            }

            if (string.IsNullOrWhiteSpace(relativeFolderPath) || string.IsNullOrWhiteSpace(targetLocalPath))
            {
                ClearLogPanel();
                LogHeader("EXTRACT FOLDER - MISSING PATH");
                LogError("Folder path and target path cannot be empty.");
                LogEnd(false);
                return;
            }

            if (!TryParseRevisionArg(revision, allowHead: true, out string rev))
            {
                ClearLogPanel();
                LogHeader("EXTRACT FOLDER - INVALID REVISION");
                LogError($"Invalid revision: \"{revision}\". Enter a positive number or HEAD.");
                LogEnd(false);
                return;
            }

            string cleanPath = ResolveRelativeInsideWorkingDir(relativeFolderPath);
            if (cleanPath == null)
            {
                ClearLogPanel();
                LogHeader("EXTRACT FOLDER - INVALID PATH");
                LogError("Path is outside the working copy or invalid.");
                LogDetail($"WorkingDir: {svnManager?.WorkingDir}");
                LogDetail($"Input:      {relativeFolderPath}");
                LogEnd(false);
                return;
            }

            string workingDirEarly = svnManager?.WorkingDir;
            if (!string.IsNullOrEmpty(workingDirEarly) && cleanPath.Length > 0)
            {
                string absSource = ToAbsolutePath(workingDirEarly, cleanPath);
                if (File.Exists(absSource))
                {
                    ClearLogPanel();
                    LogHeader("EXTRACT FOLDER - TARGET IS A FILE");
                    LogError("EXTRACT FOLDER works on FOLDERS only. The selected path is a file.");
                    LogDetail("Use EXTRACT FILE instead.");
                    LogEnd(false);
                    return;
                }
            }

            string targetFullPath = Path.GetFullPath(targetLocalPath);
            if (File.Exists(targetFullPath))
            {
                ClearLogPanel();
                LogHeader("EXTRACT FOLDER - TARGET IS A FILE");
                LogError("Target path exists as a file. Choose a new or empty folder.");
                LogDetail($"Target: {targetFullPath}");
                LogEnd(false);
                return;
            }

            if (Directory.Exists(targetFullPath) &&
                Directory.EnumerateFileSystemEntries(targetFullPath).Any())
            {
                ClearLogPanel();
                LogHeader("EXTRACT FOLDER - TARGET NOT EMPTY");
                LogError("Target folder is not empty. Exporting into it would mix old files with the snapshot.");
                LogDetail($"Target: {targetFullPath}");
                LogDetail("Choose a new or empty folder and try again.");
                LogEnd(false);
                return;
            }

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            string tempTargetPath = null;
            string displayPath = cleanPath.Length == 0 ? "<working copy root>" : cleanPath;
            ClearLogPanel();
            LogHeader($"EXTRACT FOLDER - {displayPath} @ {RevisionDisplay(rev)}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("Working directory is not set.");
                    LogElapsedAndEnd(false);
                    return;
                }

                string normalizedTarget = targetFullPath.Replace('\\', '/').TrimEnd('/');
                string normalizedRoot = Path.GetFullPath(workingDir).Replace('\\', '/').TrimEnd('/');
                if (normalizedTarget.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
                    LogWarning("Target is inside the working copy. The exported snapshot will show up as unversioned.");

                LogStep(1, 3, "Resolving remote folder URL...");

                string folderUrl = null;
                if (cleanPath.Length > 0)
                {
                    string absSource = ToAbsolutePath(workingDir, cleanPath);
                    if (Directory.Exists(absSource))
                    {
                        var (infoOut, infoErr, infoExit) = await SvnRunner.RunDetailedAsync(
                            $"info --show-item url {QuoteSvnArg(absSource)}",
                            workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);
                        if (infoExit == 0 && !string.IsNullOrWhiteSpace(infoOut))
                            folderUrl = infoOut.Trim();
                        else
                            LogDetail("Local info check missed path - attempting manual URL construction...");
                    }
                }

                if (string.IsNullOrWhiteSpace(folderUrl))
                {
                    string branchUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                    folderUrl = BuildRepoUrl(branchUrl, cleanPath);
                }

                LogDetail($"Source URL: {folderUrl}");
                LogDetail($"Target Disk Path: {targetFullPath}");

                LogStep(2, 3, $"Verifying folder exists at {RevisionDisplay(rev)}...");
                var (kindOut, kindErr, kindExit) = await SvnRunner.RunDetailedAsync(
                    $"info --show-item kind -r {rev} {QuoteSvnArg(folderUrl)}",
                    workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);

                if (kindExit != 0)
                {
                    string kindError = ExtractSvnError(kindErr);

                    if (kindError.Contains("E195012") || kindError.Contains("E160013"))
                    {
                        LogError($"Folder does NOT exist at {RevisionDisplay(rev)} under this path.");
                        LogDetail("SVN URLs are not stable over time - the folder may have been");
                        LogDetail("added later, or moved/renamed after this revision.");

                        long? earliest = null;
                        try
                        {
                            var (logOut, logErr2, logExit2) = await SvnRunner.RunDetailedAsync(
                                $"log -r 1:HEAD --limit 1 --stop-on-copy {QuoteSvnArg(folderUrl)}",
                                workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);
                            if (logExit2 == 0 && !string.IsNullOrWhiteSpace(logOut))
                                earliest = TryGetFirstRevisionFromLog(logOut);
                        }
                        catch { }

                        if (earliest.HasValue)
                        {
                            LogInfoBox(new[]
                            {
                                $"Earliest revision of this folder: r{earliest.Value}",
                                "",
                                "Options:",
                                $"  - enter a revision >= r{earliest.Value} and retry",
                                "  - or use HEAD to export the latest state"
                            });
                        }
                        else
                        {
                            LogInfoBox(new[]
                            {
                                "Options:",
                                "  - use a NEWER revision (folder was probably added later)",
                                "  - or use HEAD",
                                "  - verify manually:  svn ls -r " + rev + " <folder URL>"
                            });
                        }
                    }
                    else
                    {
                        LogError($"Folder verification failed (exit {kindExit}): {kindError}");
                    }

                    LogElapsedAndEnd(false);
                    return;
                }

                string kind = (kindOut ?? "").Trim();
                if (!kind.Equals("dir", StringComparison.OrdinalIgnoreCase))
                {
                    LogError($"Path is a '{kind}' at {RevisionDisplay(rev)}, not a folder. Use EXTRACT FILE instead.");
                    LogElapsedAndEnd(false);
                    return;
                }

                LogDetail("Folder found - proceeding with export.");

                string parentDir = Path.GetDirectoryName(targetFullPath);
                if (!string.IsNullOrEmpty(parentDir) && !Directory.Exists(parentDir))
                    Directory.CreateDirectory(parentDir);

                tempTargetPath = targetFullPath + ".svnexport-" + Guid.NewGuid().ToString("N");

                LogStep(3, 3, $"Exporting folder structure for {RevisionDisplay(rev)} (svn export)...");
                string command = $"export -r {rev} {QuoteSvnArg(folderUrl)} {QuoteSvnArg(tempTargetPath)}";
                LogCmd(command);

                var (expOut, expErr, expExit) = await SvnRunner.RunDetailedAsync(
                    command, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);
                if (expExit != 0)
                {
                    LogError($"svn export failed (exit code {expExit}): {ExtractSvnError(expErr)}");
                    LogDetail("The target folder was NOT touched.");
                    LogElapsedAndEnd(false);
                    return;
                }

                if (Directory.Exists(targetFullPath))
                    Directory.Delete(targetFullPath, recursive: false);

                Directory.Move(tempTargetPath, targetFullPath);
                tempTargetPath = null;

                try
                {
                    int fileCount = Directory.GetFiles(targetFullPath, "*", SearchOption.AllDirectories).Length;
                    long size = CalculateFolderSize(targetFullPath);
                    int dirCount = Directory.GetDirectories(targetFullPath, "*", SearchOption.AllDirectories).Length;

                    LogSuccess($"Folder exported to: {targetFullPath}");
                    LogInfoBox(new[]
                    {
                        $"Extracted Files:   {fileCount}",
                        $"Extracted Folders: {dirCount}",
                        $"Total Size:        {FormatFileSize(size)}"
                    });
                }
                catch
                {
                    LogSuccess($"Folder exported to: {targetFullPath}");
                }

                LogElapsedAndEnd(true);
            }
            catch (OperationCanceledException)
            {
                LogWarning("[Extract Folder] Cancelled. The target folder was NOT touched.");
                LogElapsedAndEnd(false);
            }
            catch (Exception ex)
            {
                LogError($"[Extract Folder Error] {ex.Message}");
                LogElapsedAndEnd(false);
            }
            finally
            {
                DeleteTempDirectoryQuiet(tempTargetPath);
                DetachOperationCts();
                ExitProcessing();
            }
        }

        // ========== REVERT PATH ==========

        public async Task RevertPathAsync(string pathFromInput)
        {
            if (string.IsNullOrWhiteSpace(pathFromInput))
            {
                LogWarning("[Revert Path] Target path cannot be empty.");
                return;
            }

            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Processing busy. Cannot revert path right now.");
                return;
            }

            string workingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                ClearLogPanel();
                LogHeader("REVERT PATH - ERROR");
                LogError("svnManager.WorkingDir is not set.");
                LogEnd(false);
                return;
            }

            string cleanRel = ResolveRelativeInsideWorkingDir(pathFromInput);
            if (cleanRel == null)
            {
                ClearLogPanel();
                LogHeader("REVERT PATH - INVALID PATH");
                LogError("Target is OUTSIDE the working copy or invalid - cannot revert.");
                LogDetail($"WorkingDir: {workingDir}");
                LogDetail($"Input:      {pathFromInput}");
                LogEnd(false);
                return;
            }

            string absPath = ToAbsolutePath(workingDir, cleanRel);
            bool isDir = Directory.Exists(absPath) && !File.Exists(absPath);
            string displayPath = cleanRel.Length == 0 ? "<working copy root>" : cleanRel;

            string revRaw = svnUI?.UpdateRevisionInput?.text?.Trim();
            bool hasRevision = !string.IsNullOrWhiteSpace(revRaw);

            if (hasRevision)
            {
                if (!TryParseRevisionArg(revRaw, allowHead: false, out string rev))
                {
                    ClearLogPanel();
                    LogHeader("REVERT PATH - INVALID REVISION");
                    LogError($"Invalid revision format: \"{revRaw}\". Enter numbers only (e.g. 150).");
                    LogDetail("Tip: leave the revision field EMPTY to revert local modifications only.");
                    LogEnd(false);
                    return;
                }

                if (cleanRel.Length == 0 || isDir)
                {
                    ClearLogPanel();
                    LogHeader("ROLLBACK TO REVISION - FOLDERS NOT SUPPORTED");
                    LogError("Rolling back a FOLDER to a revision is not supported here.");
                    LogInfoBox(new[]
                    {
                        "For folders use:",
                        "  - EXTRACT FOLDER      (standalone snapshot of r" + rev + ")",
                        "  - UPDATE TO REVISION  (whole working copy)"
                    });
                    LogEnd(false);
                    return;
                }

                string key = $"ROLLBACK|{absPath}|r{rev}";
                float timeSinceLastClick = Time.time - _lastRevertPathClickTime;

                if (timeSinceLastClick >= DoubleClickThreshold || _pendingRevertPathKey != key)
                {
                    _lastRevertPathClickTime = Time.time;
                    _pendingRevertPathKey = key;

                    ClearLogPanel();
                    LogHeader($"CONFIRMATION REQUIRED - ROLLBACK FILE TO r{rev}");
                    LogWarning($"The file will be OVERWRITTEN with its content from revision r{rev}.");
                    LogDetail($"File: {displayPath}");
                    LogDetail($"After Commit, the repository copy of this file will match r{rev}.");
                    LogDetail("Leave the revision field EMPTY to revert local modifications instead.");
                    LogDetail("Click the REVERT button ONE MORE TIME within 5 seconds to confirm.");
                    return;
                }

                _pendingRevertPathKey = null;
                await RestoreSingleFileAsync(cleanRel, rev).ConfigureAwait(false);
                return;
            }

            // Local revert: check status first, then require confirmation
            // for files and folders alike. Reverting a folder is recursive
            // and discards every local change under it.
            var (entries, statusError) = await GetStatusEntriesAsync(
                workingDir, absPath, recursive: isDir || cleanRel.Length == 0,
                CancellationToken.None).ConfigureAwait(false);

            if (entries == null)
            {
                ClearLogPanel();
                LogHeader("REVERT PATH - STATUS FAILED");
                LogError($"Cannot check status: {statusError}");
                LogDetail("Nothing was reverted.");
                LogEnd(false);
                return;
            }

            var targetEntry = FindStatusEntry(entries, absPath);
            bool targetUnversioned = targetEntry != null &&
                targetEntry.Item.Equals("unversioned", StringComparison.OrdinalIgnoreCase);

            int changeCount = entries.Count(e =>
                !e.Item.Equals("unversioned", StringComparison.OrdinalIgnoreCase) &&
                !e.Item.Equals("none", StringComparison.OrdinalIgnoreCase));
            int unversionedCount = entries.Count(e =>
                e.Item.Equals("unversioned", StringComparison.OrdinalIgnoreCase));
            int conflictedCount = entries.Count(e => e.IsConflicted);

            if (targetUnversioned && changeCount == 0)
            {
                ClearLogPanel();
                LogHeader($"REVERT PATH - {displayPath}");
                LogWarning("Target is NOT under version control (status '?').");
                LogDetail("SVN has never tracked this path - there is nothing to revert.");
                LogInfoBox(new[]
                {
                    "Options:",
                    "  1. Track it:      Add + Commit",
                    "  2. Remove it:     delete it manually (SVN ignores it)",
                    "  3. Wrong target?  Browse the ORIGINAL versioned file, not the copy"
                });
                LogEnd(true);
                return;
            }

            if (changeCount == 0)
            {
                ClearLogPanel();
                LogHeader($"REVERT PATH - {displayPath}");
                LogWarning("Nothing to revert - this target is already clean.");
                LogDetail("svn revert only discards UNCOMMITTED local edits.");
                LogDetail("It never needs a revision - it always goes back to BASE.");
                LogInfoBox(new[]
                {
                    "If you expected an action, pick your actual intent:",
                    "  - my local edits are gone?       they were already discarded",
                    "  - want the newest server state?  use UPDATE",
                    "  - want an OLD version of it?     RESTORE FILE / EXTRACT FILE",
                    "    (these DO need a revision - they must know which point",
                    "     in time to roll back to)"
                });
                LogEnd(true);
                return;
            }

            string localKey = $"LOCALREVERT|{absPath}";
            float sinceLastClick = Time.time - _lastRevertPathClickTime;

            if (sinceLastClick >= DoubleClickThreshold || _pendingRevertPathKey != localKey)
            {
                _lastRevertPathClickTime = Time.time;
                _pendingRevertPathKey = localKey;

                ClearLogPanel();
                LogHeader($"CONFIRMATION REQUIRED - REVERT {displayPath}");
                LogWarning($"{changeCount} uncommitted change(s) will be discarded permanently.");
                if (isDir || cleanRel.Length == 0)
                    LogDetail("This is a folder - revert is RECURSIVE.");
                if (conflictedCount > 0)
                    LogDetail($"Including {conflictedCount} conflicted item(s).");
                if (unversionedCount > 0)
                    LogDetail($"{unversionedCount} unversioned item(s) will be left untouched.");
                LogDetail("Click the REVERT button ONE MORE TIME within 5 seconds to confirm.");
                return;
            }

            _pendingRevertPathKey = null;

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            ClearLogPanel();
            LogHeader($"REVERT PATH - {displayPath}");
            StartOperationTimer();

            try
            {
                string typeDesc = (isDir || cleanRel.Length == 0) ? "folder (recursive)" : "file";
                LogStep(1, 2, $"Reverting {typeDesc}...");
                LogDetail($"{changeCount} uncommitted change(s) will be discarded.");

                string depthFlag = (isDir || cleanRel.Length == 0) ? "--depth infinity " : "--depth empty ";
                string revertArgs = $"revert {depthFlag}{QuoteSvnArg(absPath)}";
                LogCmd(revertArgs);

                var (revOut, revErr, revExit) = await SvnRunner.RunDetailedAsync(
                    revertArgs, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);

                foreach (var line in (revErr ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    if (!string.IsNullOrWhiteSpace(line)) LogWarning(ExtractSvnError(line));

                if (revExit != 0)
                {
                    LogError($"svn revert failed (exit code {revExit}).");
                    LogElapsedAndEnd(false);
                    return;
                }

                bool reverted = (revOut ?? "").IndexOf("Reverted", StringComparison.OrdinalIgnoreCase) >= 0;
                if (reverted) LogSuccess($"SVN reverted: {displayPath}");
                else LogWarning("SVN did not report any 'Reverted' entries.");

                LogStep(2, 2, "Refreshing working copy status...");
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);

                LogElapsedAndEnd(reverted);
            }
            catch (OperationCanceledException)
            {
                LogWarning("[Revert Path] Cancelled.");
                LogElapsedAndEnd(false);
            }
            catch (Exception ex)
            {
                LogError($"[Revert Path Error] {ex.Message}");
                LogElapsedAndEnd(false);
            }
            finally
            {
                DetachOperationCts();
                ExitProcessing();
            }
        }

        // ========== UI TARGET HELPERS ==========

        public void SetRevisionTargetPath(string relativePath, string revision = null, bool focusRevisionInput = false)
        {
            if (relativePath == null) return;
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            string normalized = NormalizePath(relativePath);
            string workingDir = svnManager?.WorkingDir;

            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                string resolved = ResolveRelativeInsideWorkingDir(normalized);
                if (resolved == null)
                {
                    LogWarning($"Revision target is outside the working copy - not stored: {relativePath}");
                    return;
                }

                normalized = resolved.Length == 0 ? "." : resolved;
            }

            string revisionText = revision?.Trim();

            void Apply()
            {
                try
                {
                    if (svnUI?.RevisionFilePathInput != null)
                    {
                        svnUI.RevisionFilePathInput.text = normalized;
                        svnUI.RevisionFilePathInput.ForceLabelUpdate();
                    }

                    if (revisionText != null && svnUI?.UpdateRevisionInput != null)
                    {
                        svnUI.UpdateRevisionInput.text = revisionText;
                        svnUI.UpdateRevisionInput.ForceLabelUpdate();
                    }

                    if (focusRevisionInput && svnUI?.UpdateRevisionInput != null)
                        svnUI.UpdateRevisionInput.ActivateInputField();
                }
                catch { }
            }

            if (UnityMainThreadDispatcher.IsMainThread) Apply();
            else UnityMainThreadDispatcher.Enqueue(Apply);
        }

        public void OpenRevisionForPath(string relativePath, string revision = null, bool focusRevisionInput = true)
        {
            SetRevisionTargetPath(relativePath, revision, focusRevisionInput);

            void OpenPanel()
            {
                try
                {
                    svnManager?.PanelHandler?.Button_OpenRevision();

                    var revPanel = UnityEngine.Object.FindFirstObjectByType<RevisionPanel>();
                    if (revPanel != null)
                        revPanel.gameObject.SetActive(true);
                }
                catch { }
            }

            if (UnityMainThreadDispatcher.IsMainThread) OpenPanel();
            else UnityMainThreadDispatcher.Enqueue(OpenPanel);
        }

        // ========== DIFF REVISION RANGE ==========

        public async Task DiffRevisionRangeAsync(string relativePath, string revisionInput, bool openExternal = false)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Another operation is currently in progress. Please wait...");
                return;
            }

            string cleanPath = ResolveRelativeInsideWorkingDir(relativePath);
            if (cleanPath == null)
            {
                ClearLogPanel();
                LogHeader("DIFF REVISION RANGE - INVALID PATH");
                LogError("A valid file or folder path inside the working copy is required.");
                LogDetail($"WorkingDir: {svnManager?.WorkingDir}");
                LogDetail($"Input:      {relativePath}");
                LogEnd(false);
                return;
            }

            string diffPath = cleanPath.Length == 0 ? "." : cleanPath;
            string displayPath = cleanPath.Length == 0 ? "<working copy root>" : cleanPath;

            var diffModule = svnManager?.GetModule<SVNDiff>();
            if (diffModule == null)
            {
                ClearLogPanel();
                LogHeader("DIFF REVISION RANGE - ERROR");
                LogError("SVNDiff module is not available.");
                LogEnd(false);
                return;
            }

            string raw = (revisionInput ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                ClearLogPanel();
                LogHeader("DIFF REVISION RANGE - NO INPUT");
                LogWarning("Enter a revision range (e.g. 120:145, 120:HEAD, PREV:145).");
                LogEnd(false);
                return;
            }

            string fromRev;
            string toRev;

            int firstColon = raw.IndexOf(':');
            if (firstColon >= 0)
            {
                if (raw.IndexOf(':', firstColon + 1) >= 0 ||
                    !IsValidDiffRevision(raw.Substring(0, firstColon), out fromRev) ||
                    !IsValidDiffRevision(raw.Substring(firstColon + 1), out toRev))
                {
                    ClearLogPanel();
                    LogHeader("DIFF REVISION RANGE - INVALID RANGE");
                    LogError($"Invalid range: \"{raw}\".");
                    LogDetail("Use e.g. 120:145, 120:HEAD or PREV:145.");
                    LogEnd(false);
                    return;
                }
            }
            else
            {
                if (!IsValidDiffRevision(raw, out toRev))
                {
                    ClearLogPanel();
                    LogHeader("DIFF REVISION RANGE - INVALID REVISION");
                    LogError($"Invalid revision: \"{raw}\".");
                    LogDetail("Use a positive number, HEAD, BASE, PREV or COMMITTED.");
                    LogEnd(false);
                    return;
                }

                fromRev = "PREV";
            }

            if (!TryEnterProcessing()) return;

            ClearLogPanel();
            LogHeader($"DIFF REVISION RANGE - {displayPath} ({fromRev}:{toRev})");
            StartOperationTimer();

            try
            {
                await diffModule.ShowRevisionRangeDiffAsync(diffPath, fromRev, toRev, openExternal).ConfigureAwait(false);
                LogSuccess($"Diff request dispatched for {displayPath} ({fromRev}:{toRev}).");
                LogElapsedAndEnd(true);
            }
            catch (Exception ex)
            {
                LogError($"[Diff Range Error] {ex.Message}");
                LogElapsedAndEnd(false);
            }
            finally
            {
                ExitProcessing();
            }
        }
    }
}