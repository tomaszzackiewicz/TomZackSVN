using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
            if (Interlocked.Exchange(ref _ownsProcessing, 0) == 1)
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

            if (sel.Equals(normRoot, StringComparison.OrdinalIgnoreCase))
            {
                relPath = ".";
                return true;
            }

            if (sel.StartsWith(normRoot + "/", StringComparison.OrdinalIgnoreCase))
            {
                relPath = sel.Substring(normRoot.Length + 1);
                return true;
            }

            LogError("Selected path is outside the Working Directory - path NOT stored.");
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
        private string ResolveRelativeInsideWorkingDir(string pathFromInput)
        {
            if (string.IsNullOrWhiteSpace(pathFromInput)) return null;

            string workingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(workingDir)) return null;

            string p = pathFromInput.Replace('\\', '/').Trim().TrimEnd('/');
            if (p.Length == 0) return null;
            if (p == ".") return "";

            if (!Path.IsPathRooted(p))
                return p.TrimStart('/');

            string root = Path.GetFullPath(workingDir).Replace('\\', '/').TrimEnd('/');
            string abs = Path.GetFullPath(p).Replace('\\', '/').TrimEnd('/');

            if (abs.Equals(root, StringComparison.OrdinalIgnoreCase))
                return "";

            if (abs.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return abs.Substring(root.Length + 1);

            return null;
        }

        private static bool StatusLineRefersToPath(string line, string absPath, string relPath)
        {
            if (string.IsNullOrWhiteSpace(line) || line.Length < 9) return false;

            string p = line.Substring(8).Trim().Replace('\\', '/').TrimEnd('/');
            string abs = (absPath ?? "").Replace('\\', '/').TrimEnd('/');
            string rel = (relPath ?? "").Replace('\\', '/').TrimEnd('/');

            return (!string.IsNullOrEmpty(abs) && p.Equals(abs, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(rel) && p.Equals(rel, StringComparison.OrdinalIgnoreCase));
        }

        // ========== HELPERS ==========
        private async Task<string> GetBranchUrlAsync(string workingDir, CancellationToken token)
        {
            var (output, error, exitCode) = await SvnRunner.RunDetailedAsync(
                "info --show-item url", workingDir, retryOnLock: true, throwOnError: false, token).ConfigureAwait(false);

            if (exitCode != 0 || string.IsNullOrWhiteSpace(output))
                throw new Exception($"Cannot resolve branch URL (svn info, exit {exitCode}): {(error ?? "").Trim()}");

            return output.Trim();
        }

        private static string QuoteSvnArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            string escaped = SVNShared.EscapeSvnArg(value);
            if (escaped.StartsWith("\"") && escaped.EndsWith("\"") && escaped.Length >= 2)
                return escaped;
            return $"\"{escaped}\"";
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
            if (bytes >= 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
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

                string rev = svnUI.UpdateRevisionInput.text?.Trim();

                if (string.IsNullOrWhiteSpace(rev))
                {
                    ClearLogPanel();
                    LogHeader("UPDATE TO HEAD");
                    LogStep(1, 1, "No revision specified. Executing standard update to HEAD...");
                    var updateModule = svnManager?.GetModule<SVNUpdate>();
                    if (updateModule != null)
                    {
                        updateModule.Update();
                        LogSuccess("Update to HEAD initiated. Monitoring progress...");
                        _ = MonitorUpdateCompletionAsync("HEAD", updateModule);
                    }
                    else
                    {
                        LogError("SVNUpdate module is not available.");
                        LogEnd(false);
                    }
                    return;
                }

                rev = rev.TrimStart('r', 'R');

                if (!int.TryParse(rev, out _))
                {
                    ClearLogPanel();
                    LogHeader("INVALID REVISION");
                    LogError($"Invalid format: \"{rev}\". Enter numbers only (e.g. 150).");
                    LogEnd(false);
                    return;
                }

                var updateModule2 = svnManager?.GetModule<SVNUpdate>();
                if (updateModule2 == null)
                {
                    ClearLogPanel();
                    LogHeader("UPDATE TO REVISION ERROR");
                    LogError("SVNUpdate module is not available.");
                    LogEnd(false);
                    return;
                }

                float now = Time.time;
                float timeSinceLastClick = now - _lastUpdateToRevClickTime;

                if (timeSinceLastClick < DoubleClickThreshold && _pendingRevision == rev)
                {
                    _pendingRevision = null;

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
                    updateModule2.UpdateToRevision(rev);

                    LogStep(2, 2, "Task handed over. Background monitor running...");
                    _ = MonitorUpdateCompletionAsync(rev, updateModule2);
                }
                else
                {
                    _lastUpdateToRevClickTime = now;
                    _pendingRevision = rev;
                    ClearLogPanel();
                    LogHeader($"CONFIRMATION REQUIRED - UPDATE r{rev}");
                    LogWarning($"Files will be overwritten to match revision r{rev}.");
                    LogDetail("Click UPDATE button ONE MORE TIME within 5 seconds to execute.");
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
                await Task.Delay(500).ConfigureAwait(false);

                int waited = 0;

                while (Volatile.Read(ref _disposed) == 0 &&
                       !SVNLogBridge.IsShuttingDown &&
                       (updateModule?.IsProcessing ?? false))
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    waited += 500;

                    if (waited % 10000 == 0)
                    {
                        LogToRevisionPanel($"Update still in progress... {waited / 1000}s elapsed");
                    }
                }

                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

                bool success = svnManager?.LastUpdateSucceeded ?? false;

                LogToRevisionPanel("");

                if (success)
                {
                    LogToRevisionPanel($"UPDATE TO {revision} COMPLETE");
                    LogToRevisionPanel("");
                    LogToRevisionPanel("  Working copy is synchronized.");
                    LogToRevisionPanel("  Check the Update Report above for details.");
                    LogToRevisionPanel("");
                    LogToRevisionPanel("REVISION PANEL OPERATION FINISHED");
                    LogToRevisionPanel("");
                    LogEnd(true);
                }
                else
                {
                    LogToRevisionPanel($"UPDATE TO {revision} FAILED");
                    LogToRevisionPanel("");
                    LogToRevisionPanel("  Update did not complete - connection dropped repeatedly");
                    LogToRevisionPanel("  or the operation was cancelled by the user.");
                    LogToRevisionPanel("  Check the SVN output panel for the full report.");
                    LogToRevisionPanel("");
                    LogToRevisionPanel("REVISION PANEL OPERATION FINISHED");
                    LogToRevisionPanel("");
                    LogEnd(false);
                }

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

            var revisionItems = SvnRevisionRangeParser.Parse(inputText);
            if (revisionItems.Count == 0)
            {
                ClearLogPanel();
                LogHeader("REVERT COMMITS - INVALID INPUT");
                LogWarning("No valid revision numbers entered.");
                LogEnd(false);
                return;
            }

            var cleanRevs = new List<string>();
            foreach (var item in revisionItems)
            {
                if (item.IsRange)
                    cleanRevs.Add($"r{item.Start}:r{item.End}");
                else
                    cleanRevs.Add($"r{item.Start}");
            }

            string revListString = cleanRevs.Count == 1
                ? $"revision {cleanRevs[0]}"
                : $"revisions: {string.Join(", ", cleanRevs)}";

            float timeSinceLastClick = Time.time - _lastRevertClickTime;

            if (timeSinceLastClick < DoubleClickThreshold && _pendingRevertInput == inputText)
            {
                _pendingRevertInput = null;
            }
            else
            {
                _lastRevertClickTime = Time.time;
                _pendingRevertInput = inputText;

                ClearLogPanel();
                LogHeader("CONFIRMATION REQUIRED - REVERT COMMITS");
                LogWarning($"About to undo: {revListString}");
                LogDetail("This will modify your working copy (reverse merge).");
                LogDetail("Click REVERT COMMITS button ONE MORE TIME within 5 seconds to confirm.");
                return;
            }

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
                    LogEnd(false);
                    return;
                }

                LogDetail("Executing reverse merge operation on working directory.");

                LogStep(1, 4, "Resolving repository URL...");
                string repoUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                LogDetail($"Source Target: {repoUrl}");

                var revArgs = new StringBuilder();
                foreach (var item in revisionItems)
                {
                    if (item.IsRange)
                        revArgs.Append($"-r {item.End}:{item.Start - 1} ");
                    else
                        revArgs.Append($"-c -{item.Start} ");
                }

                LogStep(2, 4, "Bringing working copy to a uniform revision (svn update)...");
                var (updOut, updErr, updExit) = await SvnRunner.RunDetailedAsync(
                    "update", workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);
                if (updExit != 0)
                    LogWarning($"Pre-update step non-fatal warning (exit {updExit}): {(updErr ?? "").Trim()}");
                else
                    LogDetail("Working copy updated to uniform revision.");

                LogStep(3, 4, "Executing reverse merge command...");
                string args = $"merge {revArgs}{QuoteSvnArg(repoUrl)} . --non-interactive --accept postpone";
                LogCmd(args);

                var (mergeOut, mergeErr, mergeExit) = await SvnRunner.RunDetailedAsync(
                    args, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);

                if (mergeExit != 0)
                {
                    LogError($"Reverse merge failed (exit code {mergeExit}).");
                    if (!string.IsNullOrWhiteSpace(mergeErr)) LogDetail(ExtractSvnError(mergeErr));
                    if ((mergeErr ?? "").Contains("E1950") || (mergeErr ?? "").Contains("ancestry"))
                        LogWarning("Tip: Target revision may not share ancestry. Try running SVN Update first.");
                    LogEnd(false);
                    return;
                }

                string output = mergeOut ?? "";
                bool hasConflicts = output.IndexOf("conflict", StringComparison.OrdinalIgnoreCase) >= 0
                                 || (mergeErr ?? "").IndexOf("conflict", StringComparison.OrdinalIgnoreCase) >= 0;

                if (string.IsNullOrWhiteSpace(output) || output.Contains("No changes") || output.Contains("Already merged"))
                {
                    LogWarning($"{revListString} has no effect on the current working copy.");
                    LogDetail("Changes were already reverted or do not apply here.");
                }
                else if (hasConflicts)
                {
                    LogError("Revert action produced merge conflicts!");
                    LogDetail("Use the Resolve panel to fix conflicts manually, then commit.");
                }
                else
                {
                    LogSuccess($"Reverse merge successful for {revListString}.");
                }

                LogStep(4, 4, "Refreshing working copy status...");
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);
                LogDetail("Status refresh complete.");

                if (!hasConflicts)
                {
                    var statusModule = svnManager?.GetModule<SVNStatus>();
                    var data = statusModule?.GetCurrentData();
                    if (data != null)
                    {
                        int deletedCount = data.Count(e => e.Status == "D" || e.Status == "!");
                        int modifiedCount = data.Count(e => e.Status == "M");
                        int addedCount = data.Count(e => e.Status == "A");

                        if (deletedCount > 0 || modifiedCount > 0 || addedCount > 0)
                        {
                            LogDetail("Working copy file status after revert:");
                            if (deletedCount > 0) LogDetail($"   Deleted:  {deletedCount} file(s)");
                            if (modifiedCount > 0) LogDetail($"   Modified: {modifiedCount} file(s)");
                            if (addedCount > 0) LogDetail($"   Added:    {addedCount} file(s)");
                        }
                    }

                    LogInfoBox(new[]
                    {
                        "NEXT STEP REQUIRED: Commit changes to finalize revert",
                        "Do NOT click \"Revert All\"!",
                        "It will undo this reverse merge and bring bad code back.",
                        "Use 'Commit All' to submit the undone state to repo."
                    });
                }
                StopOperationTimer();
                LogDetail($"Elapsed time: {GetElapsedTime()}");
                LogEnd(true);
            }
            catch (OperationCanceledException)
            {
                StopOperationTimer();
                LogWarning("[Revert] Task was cancelled by user.");
                LogEnd(false);
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Revert Error] {ex.Message}");
                if (ex.Message.Contains("E1950") || ex.Message.Contains("ancestry"))
                    LogWarning("Tip: Target revision may not share ancestry. Try running SVN Update first.");
                LogEnd(false);
            }
            finally
            {
                DetachOperationCts();
                ExitProcessing();
            }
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
                LogError("UpdateRevisionInput is not assigned in the SVNUI Inspector.");
                return;
            }

            string rev = svnUI.UpdateRevisionInput.text?.Trim()?.TrimStart('r', 'R');
            if (string.IsNullOrWhiteSpace(rev))
            {
                ClearLogPanel();
                LogHeader("EXPORT REVISION - NO INPUT");
                LogWarning("Please enter a valid revision number to export.");
                LogEnd(false);
                return;
            }

            if (!int.TryParse(rev, out _))
            {
                ClearLogPanel();
                LogHeader("EXPORT REVISION - INVALID FORMAT");
                LogError("Invalid revision format. Enter numbers only (e.g. 150).");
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

                await Task.Delay(500).ConfigureAwait(false);
                while (Volatile.Read(ref _disposed) == 0 &&
                       !SVNLogBridge.IsShuttingDown &&
                       (externalModule?.IsProcessing ?? false))
                {
                    await Task.Delay(500).ConfigureAwait(false);
                }

                LogStep(2, 2, "Export process finished.");

                if (externalModule.LastExportSucceeded)
                {
                    LogSuccess($"Export operation for r{rev} completed.");
                    LogDetail("Check export destination folder for output.");
                    StopOperationTimer();
                    LogDetail($"Elapsed time: {GetElapsedTime()}");
                    LogEnd(true);
                }
                else
                {
                    LogError($"Export operation for r{rev} failed - see SVN output log for details.");
                    StopOperationTimer();
                    LogDetail($"Elapsed time: {GetElapsedTime()}");
                    LogEnd(false);
                }
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Export Error] {ex.Message}");
                LogEnd(false);
            }
            finally
            {
                ExitProcessing();
            }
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

            string cleanPath = ResolveRelativeInsideWorkingDir(relativeFilePath);
            if (cleanPath == null)
            {
                ClearLogPanel();
                LogHeader("RESTORE FILE - INVALID PATH");
                LogError("Path is outside the working copy or invalid.");
                LogDetail($"WorkingDir: {svnManager?.WorkingDir}");
                LogDetail($"Input:      {relativeFilePath}");
                LogEnd(false);
                return;
            }
            if (cleanPath.Length == 0)
            {
                ClearLogPanel();
                LogHeader("RESTORE FILE - INVALID PATH");
                LogError("Path points to the working copy root - a FILE path is required.");
                LogEnd(false);
                return;
            }

            string wdEarly = svnManager?.WorkingDir;
            if (!string.IsNullOrEmpty(wdEarly))
            {
                string absTarget = Path.GetFullPath(Path.Combine(wdEarly, cleanPath.Replace('/', Path.DirectorySeparatorChar)));
                if (Directory.Exists(absTarget) && !File.Exists(absTarget))
                {
                    ClearLogPanel();
                    LogHeader("RESTORE FILE - TARGET IS A FOLDER");
                    LogError("RESTORE FILE works on FILES only. The selected path is a folder.");
                    LogInfoBox(new[]
                    {
                        "For folders use:",
                        "  - EXTRACT FOLDER      (standalone snapshot of a revision)",
                        "  - UPDATE TO REVISION  (whole working copy)"
                    });
                    LogEnd(false);
                    return;
                }
            }

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            string rev = (revision ?? "").Trim().TrimStart('r', 'R');
            ClearLogPanel();
            LogHeader($"RESTORE FILE - {cleanPath} @ r{rev}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("Working directory is not set.");
                    LogEnd(false);
                    return;
                }

                LogStep(1, 3, "Resolving target branch URL...");
                string branchUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(branchUrl))
                {
                    LogError("Cannot determine branch URL. Is this working copy valid?");
                    LogEnd(false);
                    return;
                }

                string fullUrl = $"{branchUrl.TrimEnd('/')}/{cleanPath.TrimStart('/')}";
                LogDetail($"URL: {fullUrl}");

                string fullDiskPath = Path.Combine(workingDir, cleanPath.Replace('/', Path.DirectorySeparatorChar));
                bool existedBefore = File.Exists(fullDiskPath);
                LogDetail($"Local path: {fullDiskPath}");
                LogDetail($"Target state: {(existedBefore ? "Will overwrite existing local file" : "Will create new file")}");

                string destDir = Path.GetDirectoryName(fullDiskPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    Directory.CreateDirectory(destDir);

                token.ThrowIfCancellationRequested();

                LogStep(2, 3, "Fetching file content from revision (svn cat)...");
                string args = $"cat -r {rev} {QuoteSvnArg(fullUrl)}";
                LogCmd(args);
                var (exitCode, error) = await SvnRunner.RunToFileAsync(args, workingDir, fullDiskPath).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    LogError($"Restore action failed (Exit Code {exitCode}).");
                    if (!string.IsNullOrWhiteSpace(error))
                        LogDetail(ExtractSvnError(error));
                    if (error?.Contains("E200009") == true)
                        LogWarning("File path may not exist in specified revision r" + rev);
                    try { if (File.Exists(fullDiskPath)) File.Delete(fullDiskPath); } catch { }
                    LogEnd(false);
                    return;
                }

                long fileSize = 0;
                try { fileSize = new FileInfo(fullDiskPath).Length; } catch { }

                LogStep(3, 3, "Synchronizing SVN workspace status...");
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);

                LogSuccess($"File successfully restored: {cleanPath} (r{rev})");
                LogDetail($"Extracted file size: {FormatFileSize(fileSize)}");
                LogInfoBox(new[]
                {
                    "ACTION REQUIRED: Use Commit to write this restored version into the repository."
                });
                StopOperationTimer();
                LogDetail($"Elapsed time: {GetElapsedTime()}");
                LogEnd(true);
            }
            catch (OperationCanceledException)
            {
                StopOperationTimer();
                LogWarning("[Restore File] Cancelled.");
                LogEnd(false);
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Restore File Error] {ex.Message}");
                LogEnd(false);
            }
            finally
            {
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

            string cleanPath = ResolveRelativeInsideWorkingDir(relativeFilePath);
            if (cleanPath == null)
            {
                ClearLogPanel();
                LogHeader("EXTRACT FILE - INVALID PATH");
                LogError("Path is outside the working copy or invalid.");
                LogDetail($"WorkingDir: {svnManager?.WorkingDir}");
                LogDetail($"Input:      {relativeFilePath}");
                LogEnd(false);
                return;
            }
            if (cleanPath.Length == 0)
            {
                ClearLogPanel();
                LogHeader("EXTRACT FILE - INVALID PATH");
                LogError("Path points to the working copy root - a FILE path is required.");
                LogEnd(false);
                return;
            }

            string wdEarly = svnManager?.WorkingDir;
            if (!string.IsNullOrEmpty(wdEarly))
            {
                string absTarget = Path.GetFullPath(Path.Combine(wdEarly, cleanPath.Replace('/', Path.DirectorySeparatorChar)));
                if (Directory.Exists(absTarget) && !File.Exists(absTarget))
                {
                    ClearLogPanel();
                    LogHeader("EXTRACT FILE - TARGET IS A FOLDER");
                    LogError("EXTRACT FILE works on FILES only. The selected path is a folder.");
                    LogDetail("Use EXTRACT FOLDER instead.");
                    LogEnd(false);
                    return;
                }
            }

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            string rev = (revision ?? "").Trim().TrimStart('r', 'R');
            ClearLogPanel();
            LogHeader($"EXTRACT FILE - {cleanPath} @ r{rev}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("Working directory is not set.");
                    LogEnd(false);
                    return;
                }

                LogStep(1, 3, "Resolving target branch URL...");
                string branchUrl = await GetBranchUrlAsync(workingDir, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(branchUrl))
                {
                    LogError("Cannot determine branch URL. Is this working copy valid?");
                    LogEnd(false);
                    return;
                }

                string fullUrl = $"{branchUrl.TrimEnd('/')}/{cleanPath.TrimStart('/')}";
                LogDetail($"URL: {fullUrl}");
                LogDetail($"Export Dest: {destinationPath}");

                string destDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                    Directory.CreateDirectory(destDir);

                token.ThrowIfCancellationRequested();

                LogStep(2, 3, "Downloading requested file version (svn cat)...");
                string args = $"cat -r {rev} {QuoteSvnArg(fullUrl)}";
                LogCmd(args);
                var (exitCode, error) = await SvnRunner.RunToFileAsync(args, workingDir, destinationPath).ConfigureAwait(false);

                if (exitCode != 0)
                {
                    LogError($"Extract action failed (Exit code {exitCode}).");
                    if (!string.IsNullOrWhiteSpace(error))
                        LogDetail(ExtractSvnError(error));
                    if (error?.Contains("E200009") == true)
                        LogWarning("File path may not exist in specified revision r" + rev);
                    LogEnd(false);
                    return;
                }

                long fileSize = 0;
                try { fileSize = new FileInfo(destinationPath).Length; } catch { }

                LogStep(3, 3, "Extraction finished.");
                LogSuccess($"File successfully extracted to: {destinationPath}");
                LogDetail($"Saved Size: {FormatFileSize(fileSize)}");
                LogDetail("Note: Standalone copy extracted. SVN status and local working copy are unmodified.");
                StopOperationTimer();
                LogDetail($"Elapsed time: {GetElapsedTime()}");
                LogEnd(true);
            }
            catch (OperationCanceledException)
            {
                StopOperationTimer();
                LogWarning("[Extract File] Cancelled.");
                LogEnd(false);
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Extract File Error] {ex.Message}");
                LogEnd(false);
            }
            finally
            {
                DetachOperationCts();
                ExitProcessing();
            }
        }

        // ========== EXTRACT FOLDER ==========
        public async Task ExtractFolderToAsync(string relativeFolderPath, string revision, string targetLocalPath)
        {
            if (string.IsNullOrWhiteSpace(relativeFolderPath) || string.IsNullOrWhiteSpace(targetLocalPath))
                throw new ArgumentException("Folder path and target path cannot be empty.");
            if (string.IsNullOrWhiteSpace(revision))
                throw new ArgumentException("Revision cannot be empty.", nameof(revision));

            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Processing busy. Cannot extract folder right now.");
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

            string wdEarly = svnManager?.WorkingDir;
            if (!string.IsNullOrEmpty(wdEarly) && cleanPath.Length > 0)
            {
                string absTarget = Path.GetFullPath(Path.Combine(wdEarly, cleanPath.Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(absTarget))
                {
                    ClearLogPanel();
                    LogHeader("EXTRACT FOLDER - TARGET IS A FILE");
                    LogError("EXTRACT FOLDER works on FOLDERS only. The selected path is a file.");
                    LogDetail("Use EXTRACT FILE instead.");
                    LogEnd(false);
                    return;
                }
            }

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            string normalizedPath = cleanPath.Length == 0 ? "." : SvnRunner.SanitizeSvnPath(cleanPath);
            string rev = revision.Trim().TrimStart('r', 'R');
            string revDisplay = rev.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? "HEAD" : $"r{rev}";

            ClearLogPanel();
            LogHeader($"EXTRACT FOLDER - {(cleanPath.Length == 0 ? "<repository root>" : normalizedPath)} @ {revDisplay}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("Working directory is not set.");
                    LogEnd(false);
                    return;
                }

                LogStep(1, 3, "Resolving remote folder URL...");

                string folderUrl = null;

                if (cleanPath.Length > 0)
                {
                    var (infoOut, infoErr, infoExit) = await SvnRunner.RunDetailedAsync(
                        $"info --show-item url {QuoteSvnArg(normalizedPath)}",
                        workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);
                    if (infoExit == 0 && !string.IsNullOrWhiteSpace(infoOut))
                        folderUrl = infoOut.Trim();
                    else
                        LogDetail("Local info check missed path - attempting manual URL construction...");
                }

                if (string.IsNullOrWhiteSpace(folderUrl))
                {
                    var (rootOut, rootErr, rootExit) = await SvnRunner.RunDetailedAsync(
                        "info --show-item url", workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);
                    if (rootExit != 0 || string.IsNullOrWhiteSpace(rootOut))
                    {
                        LogError($"Cannot determine repository URL (exit {rootExit}): {ExtractSvnError(rootErr)}");
                        LogEnd(false);
                        return;
                    }
                    string root = rootOut.Trim().TrimEnd('/');
                    folderUrl = cleanPath.Length == 0 ? root : $"{root}/{normalizedPath.TrimStart('/')}";
                }

                LogDetail($"Source URL: {folderUrl}");
                LogDetail($"Target Disk Path: {targetLocalPath}");

                LogStep(2, 3, $"Verifying folder exists at {revDisplay}...");
                var (lsOut, lsErr, lsExit) = await SvnRunner.RunDetailedAsync(
                    $"ls -r {rev} {QuoteSvnArg(folderUrl)}",
                    workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);

                if (lsExit != 0)
                {
                    string lsError = ExtractSvnError(lsErr);

                    if (lsError.Contains("E195012"))
                    {
                        LogError($"Folder does NOT exist at {revDisplay} under this path.");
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
                                "  - or leave the field empty (HEAD) to export the latest state"
                            });
                        }
                        else
                        {
                            LogInfoBox(new[]
                            {
                                "Options:",
                                "  - use a NEWER revision (folder was probably added later)",
                                "  - or leave the field empty (HEAD)",
                                "  - verify manually:  svn ls -r " + rev + " <folder URL>"
                            });
                        }
                    }
                    else
                    {
                        LogError($"Folder verification failed (exit {lsExit}): {lsError}");
                    }
                    LogEnd(false);
                    return;
                }

                LogDetail("Folder found - proceeding with export.");

                LogStep(3, 3, $"Exporting folder structure for {revDisplay} (svn export)...");
                string command = $"export -r {rev} {QuoteSvnArg(folderUrl)} {QuoteSvnArg(targetLocalPath)} --force";
                LogCmd(command);

                var (expOut, expErr, expExit) = await SvnRunner.RunDetailedAsync(
                    command, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);
                if (expExit != 0)
                {
                    LogError($"svn export failed (exit code {expExit}): {ExtractSvnError(expErr)}");
                    LogEnd(false);
                    return;
                }

                try
                {
                    int fileCount = Directory.GetFiles(targetLocalPath, "*", SearchOption.AllDirectories).Length;
                    long size = CalculateFolderSize(targetLocalPath);
                    int dirCount = Directory.GetDirectories(targetLocalPath, "*", SearchOption.AllDirectories).Length;

                    LogSuccess($"Folder exported to: {targetLocalPath}");
                    LogInfoBox(new[]
                    {
                        $"Extracted Files:   {fileCount}",
                        $"Extracted Folders: {dirCount}",
                        $"Total Size:        {FormatFileSize(size)}"
                    });
                }
                catch
                {
                    LogSuccess($"Folder exported to: {targetLocalPath}");
                }
                StopOperationTimer();
                LogDetail($"Elapsed time: {GetElapsedTime()}");
                LogEnd(true);
            }
            catch (OperationCanceledException)
            {
                StopOperationTimer();
                LogWarning("[Extract Folder] Cancelled.");
                LogEnd(false);
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Extract Folder Error] {ex.Message}");
                LogEnd(false);
            }
            finally
            {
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

            string revRaw = svnUI?.UpdateRevisionInput?.text?.Trim();
            string rev = revRaw?.TrimStart('r', 'R');
            bool hasRevision = !string.IsNullOrWhiteSpace(revRaw);

            if (hasRevision && (!long.TryParse(rev, out long revNum) || revNum <= 0))
            {
                ClearLogPanel();
                LogHeader("REVERT PATH - INVALID REVISION");
                LogError($"Invalid revision format: \"{revRaw}\". Enter numbers only (e.g. 150).");
                LogDetail("Tip: leave the revision field EMPTY to revert local modifications only.");
                LogEnd(false);
                return;
            }

            if (hasRevision)
            {
                string key = $"REVERT|{pathFromInput}|r{rev}";
                float timeSinceLastClick = Time.time - _lastRevertPathClickTime;

                if (timeSinceLastClick >= DoubleClickThreshold || _pendingRevertPathKey != key)
                {
                    _lastRevertPathClickTime = Time.time;
                    _pendingRevertPathKey = key;

                    ClearLogPanel();
                    LogHeader($"CONFIRMATION REQUIRED - ROLLBACK FILE TO r{rev}");
                    LogWarning("The file will be OVERWRITTEN with its content from revision r" + rev + ".");
                    LogDetail("After Commit, the repository copy of this file will match r" + rev + ".");
                    LogDetail("Leave the revision field EMPTY to revert local modifications instead.");
                    LogDetail("Click the REVERT button ONE MORE TIME within 5 seconds to confirm.");
                    return;
                }
                _pendingRevertPathKey = null;

                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    ClearLogPanel();
                    LogHeader("ROLLBACK TO REVISION - ERROR");
                    LogError("svnManager.WorkingDir is not set.");
                    LogEnd(false);
                    return;
                }

                string cleanRel = ResolveRelativeInsideWorkingDir(pathFromInput);
                if (cleanRel == null)
                {
                    ClearLogPanel();
                    LogHeader("ROLLBACK TO REVISION - INVALID PATH");
                    LogError("Path is outside the working copy or invalid.");
                    LogDetail($"WorkingDir: {workingDir}");
                    LogDetail($"Input:      {pathFromInput}");
                    LogEnd(false);
                    return;
                }
                if (cleanRel.Length == 0)
                {
                    ClearLogPanel();
                    LogHeader("ROLLBACK TO REVISION - INVALID PATH");
                    LogError("Path points to the working copy root - a FILE path is required.");
                    LogEnd(false);
                    return;
                }

                string absPath = Path.GetFullPath(Path.Combine(workingDir, cleanRel.Replace('/', Path.DirectorySeparatorChar)));
                if (Directory.Exists(absPath) && !File.Exists(absPath))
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

                await RestoreSingleFileAsync(cleanRel, rev).ConfigureAwait(false);
                return;
            }

            if (!TryEnterProcessing()) return;

            CancellationToken token = AttachOperationCts();
            ClearLogPanel();
            LogHeader($"REVERT PATH - {pathFromInput}");
            StartOperationTimer();

            try
            {
                string workingDir = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogError("[Revert Path] svnManager.WorkingDir is not set.");
                    LogEnd(false);
                    return;
                }

                string cleanRel = ResolveRelativeInsideWorkingDir(pathFromInput);
                if (cleanRel == null)
                {
                    LogError("Target is OUTSIDE the working copy or invalid - cannot revert.");
                    LogDetail($"WorkingDir: {workingDir}");
                    LogDetail($"Input:      {pathFromInput}");
                    LogEnd(false);
                    return;
                }

                string absPath = cleanRel.Length == 0
                    ? Path.GetFullPath(workingDir)
                    : Path.GetFullPath(Path.Combine(workingDir, cleanRel.Replace('/', Path.DirectorySeparatorChar)));

                bool isDir = Directory.Exists(absPath) && !File.Exists(absPath);
                string typeDesc = isDir ? "folder (recursive)" : "file";

                LogStep(1, 3, $"Checking uncommitted changes on {typeDesc}...");
                var (stOut, stErr, stExit) = await SvnRunner.RunDetailedAsync(
                    $"status {QuoteSvnArg(absPath)}", workingDir, retryOnLock: false, throwOnError: false, token: token).ConfigureAwait(false);

                if (stExit != 0)
                    LogWarning($"Status pre-check failed (exit {stExit}): {ExtractSvnError(stErr)}");

                var statusLines = (stOut ?? "")
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0)
                    .ToList();

                bool targetUnversioned = statusLines.Any(l =>
                    l.StartsWith("?") && StatusLineRefersToPath(l, absPath, cleanRel));
                int changeCount = statusLines.Count(l => l[0] != '?');

                if (targetUnversioned)
                {
                    LogWarning("Target is NOT under version control (status '?').");
                    LogDetail("SVN has never tracked this file - there is nothing to revert.");
                    LogInfoBox(new[]
                    {
                        "Options:",
                        "  1. Track it:      Add + Commit",
                        "  2. Remove it:     delete it manually (SVN ignores it)",
                        "  3. Wrong target?  Browse the ORIGINAL versioned file, not the copy"
                    });
                    StopOperationTimer();
                    LogDetail($"Elapsed time: {GetElapsedTime()}");
                    LogEnd(true);
                    return;
                }

                if (changeCount == 0)
                {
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
                    StopOperationTimer();
                    LogDetail($"Elapsed time: {GetElapsedTime()}");
                    LogEnd(true);
                    return;
                }

                LogDetail($"{changeCount} uncommitted change(s) will be discarded.");

                LogStep(2, 3, $"Reverting {typeDesc}...");
                string depthFlag = isDir ? "--depth infinity " : "";
                string revertArgs = $"revert {depthFlag}{QuoteSvnArg(absPath)}";
                LogCmd(revertArgs);

                var (revOut, revErr, revExit) = await SvnRunner.RunDetailedAsync(
                    revertArgs, workingDir, retryOnLock: true, throwOnError: false, token: token).ConfigureAwait(false);

                foreach (var line in (revErr ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    if (!string.IsNullOrWhiteSpace(line)) LogWarning(ExtractSvnError(line));

                if (revExit != 0)
                {
                    LogError($"svn revert failed (exit code {revExit}).");
                    LogEnd(false);
                    return;
                }

                bool reverted = (revOut ?? "").IndexOf("Reverted", StringComparison.OrdinalIgnoreCase) >= 0;
                if (reverted) LogSuccess($"SVN reverted: {absPath}");
                else LogWarning("SVN did not report any 'Reverted' entries.");

                LogStep(3, 3, "Refreshing working copy status...");
                if (svnManager != null)
                    await svnManager.RefreshStatus().ConfigureAwait(false);

                StopOperationTimer();
                LogDetail($"Elapsed time: {GetElapsedTime()}");
                LogEnd(reverted);
            }
            catch (OperationCanceledException)
            {
                StopOperationTimer();
                LogWarning("[Revert Path] Cancelled.");
                LogEnd(false);
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Revert Path Error] {ex.Message}");
                LogEnd(false);
            }
            finally
            {
                DetachOperationCts();
                ExitProcessing();
            }
        }

        // ========== ERROR PARSING HELPERS ==========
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

        public void SetRevisionTargetPath(string relativePath, string revision = null, bool focusRevisionInput = false)
        {
            if (relativePath == null) return;

            string normalized = NormalizePath(relativePath);
            string workingDir = svnManager?.WorkingDir;
            if (!string.IsNullOrWhiteSpace(workingDir))
            {
                string resolved = ResolveRelativeInsideWorkingDir(normalized);
                if (!string.IsNullOrEmpty(resolved))
                    normalized = resolved;
            }

            void Apply()
            {
                try
                {
                    if (svnUI?.RevisionFilePathInput != null)
                    {
                        svnUI.RevisionFilePathInput.text = normalized;
                        svnUI.RevisionFilePathInput.ForceLabelUpdate();
                    }

                    if (revision != null && svnUI?.UpdateRevisionInput != null)
                    {
                        svnUI.UpdateRevisionInput.text = revision;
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

        public async Task DiffRevisionRangeAsync(string relativePath, string revisionInput, bool openExternal = false)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (IsProcessing)
            {
                LogWarning("Another operation is currently in progress. Please wait...");
                return;
            }

            string cleanPath = ResolveRelativeInsideWorkingDir(relativePath);
            if (string.IsNullOrEmpty(cleanPath))
            {
                ClearLogPanel();
                LogHeader("DIFF REVISION RANGE - INVALID PATH");
                LogError("A valid file or folder path inside the working copy is required.");
                LogEnd(false);
                return;
            }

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

            if (raw.Contains(':'))
            {
                var parts = raw.Split(new[] { ':' }, 2);
                fromRev = parts[0].Trim();
                toRev = parts[1].Trim();
            }
            else
            {
                fromRev = "PREV";
                toRev = raw;
            }

            if (!TryEnterProcessing()) return;

            ClearLogPanel();
            LogHeader($"DIFF REVISION RANGE - {cleanPath} ({raw})");
            StartOperationTimer();

            try
            {
                await diffModule.ShowRevisionRangeDiffAsync(cleanPath, fromRev, toRev, openExternal).ConfigureAwait(false);
                LogSuccess($"Diff request dispatched for {cleanPath} ({fromRev}:{toRev}).");
                StopOperationTimer();
                LogDetail($"Elapsed time: {GetElapsedTime()}");
                LogEnd(true);
            }
            catch (Exception ex)
            {
                StopOperationTimer();
                LogError($"[Diff Range Error] {ex.Message}");
                LogEnd(false);
            }
            finally
            {
                ExitProcessing();
            }
        }
    }
}