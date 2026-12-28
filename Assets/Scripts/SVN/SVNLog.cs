using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNLog : SVNBase, IDisposable
    {
        private CancellationTokenSource _logCts;
        private readonly SemaphoreSlim _processingLock = new SemaphoreSlim(1, 1);
        private int _disposed;
        private int _processingFlag;
        private int _ownsProcessing;

        public SVNLog(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        public void Cancel()
        {
            try
            {
                var cts = Volatile.Read(ref _logCts);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        public async void ShowLog()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            int count = ParseLogCount();
            try { await ShowLogAsync(count).ConfigureAwait(false); }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Critical Log Error:</color> {EscapeTmpText(ex.Message)}");
            }
        }

        public async void ShowLogForPath(string relativePath)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            int count = ParseLogCount();
            try { await ShowLogForPathAsync(relativePath, count).ConfigureAwait(false); }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Critical Log Error:</color> {EscapeTmpText(ex.Message)}");
            }
        }

        public void ClearLog()
        {
            if (SVNLogBridge.IsShuttingDown) return;
            SVNLogBridge.ClearConsole();
        }

        private static void LogSafe(string msg, bool? append = null)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(msg)) return;
            if (append.HasValue)
                SVNLogBridge.LogLine(msg, append: append.Value);
            else
                SVNLogBridge.LogLine(msg);
        }

        private async Task ShowLogAsync(int count)
        {
            if (!await TryEnterProcessingAsync().ConfigureAwait(false))
            {
                LogSafe("<color=#FFAA00>[Log]</color> Another log operation is already running.");
                return;
            }

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrEmpty(root))
                {
                    LogSafe("<color=#FFAA00>Error:</color> Path not found.");
                    return;
                }

                var token = ResetCts(TimeSpan.FromSeconds(60));

                LogSafe(
                    $"[{DateTime.Now:HH:mm:ss}] <color=#00FF99>Fetching last {count} log entries...</color>",
                    append: false);

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string output = await LogAsync(root, count, token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output))
                {
                    LogSafe("<color=yellow>No history found for this path.</color>");
                }
                else
                {
                    await RenderLogOutputAsync(output).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                LogSafe("<color=#8B0000>Log request cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Log Error:</color> {EscapeTmpText(ex.Message)}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task ShowLogForPathAsync(string relativePath, int count)
        {
            if (!await TryEnterProcessingAsync().ConfigureAwait(false))
            {
                LogSafe("<color=#FFAA00>[Log]</color> Another log operation is already running.");
                return;
            }

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrEmpty(root))
                {
                    LogSafe("<color=#FFAA00>Error:</color> Path not found.");
                    return;
                }

                relativePath = SvnRunner.ForceCleanPath(relativePath);
                if (string.IsNullOrWhiteSpace(relativePath))
                    return;

                if (string.Equals(relativePath, ".svn-root", StringComparison.Ordinal))
                    relativePath = ".";

                bool isServerUrl =
                    relativePath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.StartsWith("svn://", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase) ||
                    relativePath.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

                string targetPath;
                if (isServerUrl)
                {
                    targetPath = relativePath;
                }
                else
                {
                    root = SvnRunner.ForceCleanPath(root);
                    targetPath = SvnRunner.ForceCleanPath(Path.Combine(root, relativePath));
                }

                var token = ResetCts(TimeSpan.FromSeconds(60));

                LogSafe($"<color=#00FF99>Fetching history for: {EscapeTmpText(targetPath)}</color>", append: false);

                if (!isServerUrl)
                {
                    string statusCheck = await SvnRunner.RunAsync(
                        $"status \"{EscapeSvnArg(relativePath)}\"", root, token: token).ConfigureAwait(false);

                    if (!string.IsNullOrEmpty(statusCheck) &&
                        statusCheck.TrimStart().StartsWith("?", StringComparison.Ordinal))
                    {
                        LogSafe("<color=yellow>File is not under version control – no history available.</color>");
                        return;
                    }
                }

                string output = await SvnRunner.RunAsync(
                    $"log -l {count} \"{EscapeSvnArg(targetPath)}\"", root, token: token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output))
                {
                    LogSafe("<color=yellow>No history found for this file.</color>");
                }
                else
                {
                    await RenderLogOutputAsync(output).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                LogSafe("<color=#8B0000>Log request cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Log Error:</color> {EscapeTmpText(ex.Message)}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        private static string EscapeSvnArg(string arg) => SVNShared.EscapeSvnArg(arg);

        private static string StripBanner(string rawText)
        {
            if (string.IsNullOrEmpty(rawText)) return rawText;
            string[] lines = rawText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            var result = new List<string>(lines.Length);
            foreach (string line in lines)
            {
                if (line.StartsWith("===", StringComparison.Ordinal)) continue;
                result.Add(line);
            }
            return string.Join("\n", result);
        }

        private async Task RenderLogOutputAsync(string output)
        {
            string coloredOutput = ApplyColoring(StripBanner(output));
            LogSafe("<color=#444444>------------------------------------------</color>");
            LogSafe(coloredOutput);
            LogSafe("<color=#444444>------------------------------------------</color>");
            await ScrollToBottomOnMainThreadAsync().ConfigureAwait(false);
        }

        private CancellationToken ResetCts(TimeSpan timeout)
        {
            var newCts = new CancellationTokenSource(timeout);
            var oldCts = Interlocked.Exchange(ref _logCts, newCts);

            if (oldCts != null)
                SVNShared.CancelAndDisposeLater(oldCts);

            return newCts.Token;
        }

        public static Task<string> LogAsync(string workingDir, int lastN = 10, CancellationToken token = default)
        {
            return SvnRunner.RunAsync($"log -l {lastN}", workingDir, token: token);
        }

        private int ParseLogCount()
        {
            int count = 10;
            if (svnUI?.LogCountInputField != null &&
                !string.IsNullOrWhiteSpace(svnUI.LogCountInputField.text) &&
                int.TryParse(svnUI.LogCountInputField.text, out int parsed))
            {
                count = parsed;
            }
            return Mathf.Clamp(count, 1, 500);
        }

        private static string ApplyColoring(string rawText)
        {
            if (string.IsNullOrEmpty(rawText)) return rawText;

            string[] lines = rawText.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            var compressedLines = new List<string>(lines.Length);

            foreach (string rawLine in lines)
            {
                string trimmed = rawLine.TrimEnd();
                string line = EscapeTmpText(trimmed);

                if (trimmed.StartsWith("r", StringComparison.Ordinal) && trimmed.Contains(" | "))
                    compressedLines.Add($"<color=yellow><b>{line}</b></color>");
                else if (trimmed.StartsWith("---", StringComparison.Ordinal))
                    compressedLines.Add($"<color=#444444>{line}</color>");
                else
                    compressedLines.Add($"<color=#E6E6E6>{line}</color>");
            }

            return string.Join("\n", compressedLines);
        }

        private static string EscapeTmpText(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            return s.Replace("<", "<noparse><</noparse>")
                    .Replace(">", "<noparse>></noparse>");
        }

        private Task ScrollToBottomOnMainThreadAsync()
        {
            var tcs = new TaskCompletionSource<bool>();

            if (SVNLogBridge.IsShuttingDown || Volatile.Read(ref _disposed) == 1)
            {
                tcs.TrySetResult(false);
                return tcs.Task;
            }

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                try
                {
                    if (svnUI?.LogScrollRect != null)
                    {
                        Canvas.ForceUpdateCanvases();
                        svnUI.LogScrollRect.verticalNormalizedPosition = 0f;
                    }
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return tcs.Task;
        }

        private async Task<bool> TryEnterProcessingAsync()
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1) return false;

            try
            {
                if (!await _processingLock.WaitAsync(0).ConfigureAwait(false))
                {
                    Interlocked.Exchange(ref _processingFlag, 0);
                    return false;
                }
            }
            catch (ObjectDisposedException)
            {
                Interlocked.Exchange(ref _processingFlag, 0);
                return false;
            }

            if (Volatile.Read(ref _disposed) == 1)
            {
                try { _processingLock.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
                Interlocked.Exchange(ref _processingFlag, 0);
                return false;
            }

            Interlocked.Exchange(ref _ownsProcessing, 1);
            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            if (Interlocked.Exchange(ref _ownsProcessing, 0) == 1)
                IsProcessing = false;

            Interlocked.Exchange(ref _processingFlag, 0);

            try { _processingLock.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            Cancel();

            var cts = Interlocked.Exchange(ref _logCts, null);
            if (cts != null)
                SVNShared.CancelAndDisposeLater(cts);

            try { _processingLock.Dispose(); } catch { }
            GC.SuppressFinalize(this);
        }

        public void OpenLogForPath(string relativePath)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (string.IsNullOrWhiteSpace(relativePath))
            {
                LogSafe("<color=#FFAA00>[Log]</color> No file path provided.");
                return;
            }

            int count = ParseLogCount();

            void OpenAndFetch()
            {
                try
                {
                    var panelHandler = svnManager?.PanelHandler;
                    if (panelHandler != null)
                    {
                        var method = panelHandler.GetType().GetMethod(
                            "Button_OpenLog",
                            System.Reflection.BindingFlags.Instance |
                            System.Reflection.BindingFlags.Public |
                            System.Reflection.BindingFlags.NonPublic);
                        method?.Invoke(panelHandler, null);
                    }

                    if (svnUI?.LogScrollRect != null)
                    {
                        Transform current = svnUI.LogScrollRect.transform;
                        Canvas rootCanvas = svnUI.LogScrollRect.GetComponentInParent<Canvas>();
                        Transform stopAt = rootCanvas != null ? rootCanvas.transform : null;

                        while (current != null && current != stopAt)
                        {
                            if (!current.gameObject.activeSelf)
                                current.gameObject.SetActive(true);
                            current = current.parent;
                        }

                        current?.SetAsLastSibling();
                    }
                }
                catch { }
            }

            if (UnityMainThreadDispatcher.IsMainThread)
                OpenAndFetch();
            else
                UnityMainThreadDispatcher.Enqueue(OpenAndFetch);

            if (Volatile.Read(ref _disposed) == 0 && !SVNLogBridge.IsShuttingDown)
                _ = ShowLogForPathAsync(relativePath, count);
        }
    }
}
