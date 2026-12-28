using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;

namespace SVN.Core
{
    public static class SVNLogBridge
    {
        private static readonly Regex RichTextRegex = new Regex(@"<[^>]*>", RegexOptions.Compiled);
        private const float DefaultNotificationDuration = 5f;
        private const int FlushThreshold = 10;
        private const int FlushDelayMs = 200;
        private const int FileFlushDelayMs = 250;

        private const int MaxUILines = 500;
        private const int TrimBatch = 50;
        private const int MaxFieldLines = 400;

        private static readonly object _bufferLock = new object();
        private static readonly List<string> _buffer = new List<string>();
        private static bool _flushScheduled;
        private static Timer _flushTimer;
        private static readonly object _timerLock = new object();

        private static readonly object _fieldLock = new object();
        private static readonly Dictionary<TextMeshProUGUI, StringBuilder> _fieldBuffers =
            new Dictionary<TextMeshProUGUI, StringBuilder>();
        private static int _fieldFlushQueued;

        [ThreadStatic] private static bool _inGlobalHandler;

        private static readonly StringBuilder _fullLogBuilder = new StringBuilder(16 * 1024);
        private static readonly Queue<string> _allLines = new Queue<string>(MaxUILines + TrimBatch + 8);

        private static bool _globalHandlingEnabled;
        private static int _clearTooltipQueued;

        private static volatile bool _shutdown;

        private static readonly ConcurrentQueue<(string text, string level)> _fileLogQueue =
            new ConcurrentQueue<(string text, string level)>();
        private static readonly object _fileFlushLock = new object();
        private static CancellationTokenSource _fileFlushCts = new CancellationTokenSource();
        private static Task _fileFlushTask;

#if UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetDomainState()
        {
            Shutdown();

            lock (_fileFlushLock)
            {
                try { _fileFlushCts?.Dispose(); } catch { }
                _fileFlushCts = new CancellationTokenSource();
                _fileFlushTask = null;
            }

            lock (_bufferLock)
            {
                _buffer.Clear();
                _allLines.Clear();
                _fullLogBuilder.Clear();
            }

            lock (_fieldLock)
            {
                _fieldBuffers.Clear();
            }

            _fieldFlushQueued = 0;
            _clearTooltipQueued = 0;
            _globalHandlingEnabled = false;
            _shutdown = false;
        }
#endif

        public static bool IsShuttingDown => _shutdown;

        private static string NormalizeForDisplay(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.IndexOf('\\') >= 0 ? text.Replace('\\', '/') : text;
        }

        private static string StripRichText(string input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;

            int openIdx = input.IndexOf('<');
            if (openIdx < 0)
                return input;

            var sb = new StringBuilder(input.Length);
            int i = 0;

            while (i < input.Length)
            {
                char c = input[i];
                if (c == '<')
                {
                    int closeIdx = input.IndexOf('>', i + 1);
                    if (closeIdx >= 0)
                    {
                        i = closeIdx + 1;
                        continue;
                    }
                }

                sb.Append(c);
                i++;
            }

            return sb.ToString();
        }

        private static int LevelPriority(string level)
        {
            if (string.Equals(level, "UNHANDLED_DOMAIN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "UNOBSERVED_TASK", StringComparison.OrdinalIgnoreCase))
                return 4;

            if (string.Equals(level, "EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase))
                return 3;

            if (string.Equals(level, "WARN", StringComparison.OrdinalIgnoreCase))
                return 2;

            if (string.Equals(level, "SHUTDOWN", StringComparison.OrdinalIgnoreCase))
                return 1;

            return 0;
        }

        private static void EnqueueFileLog(string text, string level)
        {
            if (string.IsNullOrEmpty(text) || _shutdown) return;

            _fileLogQueue.Enqueue((text, level ?? "INFO"));

            lock (_fileFlushLock)
            {
                if (_shutdown) return;

                if (_fileFlushCts == null || _fileFlushCts.IsCancellationRequested)
                    _fileFlushCts = new CancellationTokenSource();

                if (_fileFlushTask == null || _fileFlushTask.IsCompleted)
                {
                    CancellationToken token = _fileFlushCts.Token;
                    _fileFlushTask = Task.Run(() => FileFlushLoopAsync(token), token);
                }
            }
        }

        private static async Task FileFlushLoopAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(FileFlushDelayMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            DrainFileQueue(finalFlush: false);
        }

        private static void DrainFileQueue(bool finalFlush)
        {
            if (!finalFlush && _shutdown)
                return;

            while (true)
            {
                if (!finalFlush && _shutdown)
                    return;

                StringBuilder sb = null;
                string topLevel = finalFlush ? "SHUTDOWN" : "INFO";
                int topPriority = finalFlush ? 1 : -1;
                int dequeued = 0;

                while (dequeued < 2048 && _fileLogQueue.TryDequeue(out var item))
                {
                    dequeued++;
                    sb ??= new StringBuilder(4096);
                    sb.AppendLine(item.text);

                    int prio = LevelPriority(item.level);
                    if (prio >= topPriority)
                    {
                        topPriority = prio;
                        topLevel = item.level;
                    }
                }

                if (sb == null || sb.Length == 0)
                    return;

                try
                {
                    SVNLogger.LogToFile(sb.ToString(), topLevel);
                }
                catch
                {
                    // Logger may already be closing during teardown.
                }

                if (_fileLogQueue.IsEmpty)
                    return;
            }
        }

        public static void EnableGlobalExceptionHandling()
        {
            if (_globalHandlingEnabled || _shutdown) return;

            Application.logMessageReceivedThreaded += HandleUnityLog;
            AppDomain.CurrentDomain.UnhandledException += HandleAppDomainException;
            TaskScheduler.UnobservedTaskException += HandleUnobservedTaskException;

            _globalHandlingEnabled = true;
            LogLine("<color=#00FF99>[SVNLogBridge] Global exception handling enabled.</color>", true, "INFO");
        }

        public static void DisableGlobalExceptionHandling()
        {
            if (!_globalHandlingEnabled) return;

            Application.logMessageReceivedThreaded -= HandleUnityLog;
            AppDomain.CurrentDomain.UnhandledException -= HandleAppDomainException;
            TaskScheduler.UnobservedTaskException -= HandleUnobservedTaskException;

            _globalHandlingEnabled = false;
        }

        private static void HandleUnityLog(string logString, string stackTrace, LogType type)
        {
            if (_shutdown || _inGlobalHandler) return;
            if (type != LogType.Exception && type != LogType.Error) return;

            _inGlobalHandler = true;
            try
            {
                string msg = $"<color=#FF0000><b>[UNITY {type}]</b> {logString}</color>\n<color=88CCFF>{stackTrace}</color>";
                LogLine(msg, true, type.ToString());
            }
            finally
            {
                _inGlobalHandler = false;
            }
        }

        private static void HandleAppDomainException(object sender, UnhandledExceptionEventArgs e)
        {
            if (_shutdown || _inGlobalHandler) return;
            if (e.ExceptionObject is not Exception ex) return;

            _inGlobalHandler = true;
            try
            {
                LogException(ex, true, "UNHANDLED_DOMAIN");
            }
            finally
            {
                _inGlobalHandler = false;
            }
        }

        private static void HandleUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            if (_shutdown || _inGlobalHandler) return;

            _inGlobalHandler = true;
            try
            {
                LogException(e.Exception, true, "UNOBSERVED_TASK");
                e.SetObserved();
            }
            finally
            {
                _inGlobalHandler = false;
            }
        }

        public static void LogToFile(string message, string level = "INFO")
        {
            if (_shutdown || string.IsNullOrEmpty(message)) return;
            string cleanMessage = StripRichText(NormalizeForDisplay(message));
            EnqueueFileLog(cleanMessage, level);
        }

        public static void LogLine(string message, bool append = true, string level = "INFO")
        {
            if (_shutdown || string.IsNullOrWhiteSpace(message)) return;

            message = NormalizeForDisplay(message);

            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            string uiMessage = $"<color=blue>[{timestamp}]</color> {message}";
            string cleanMessage = StripRichText(message);

            EnqueueFileLog(cleanMessage, level);

            if (!append)
            {
                FlushImmediate(uiMessage, clear: true);
                return;
            }

            bool forceFlush =
                string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "UNHANDLED_DOMAIN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "UNOBSERVED_TASK", StringComparison.OrdinalIgnoreCase);

            int count;
            lock (_bufferLock)
            {
                _buffer.Add(uiMessage);
                count = _buffer.Count;
            }

            if (forceFlush || count >= FlushThreshold)
                FlushImmediate();
            else
                ScheduleFlush();
        }

        public static void LogError(string message, bool append = true)
        {
            LogLine($"<color=#FF8800><b>[ERROR]</b> {message}</color>", append, "ERROR");
        }

        public static void LogWarning(string message, bool append = true)
        {
            LogLine($"<color=#FFAA00><b>[WARN]</b> {message}</color>", append, "WARN");
        }

        public static void LogPollingError(
            int exitCode,
            string errorOutput,
            bool isShuttingDown,
            CancellationToken shutdownToken)
        {
            bool emptyKilledOnShutdown =
                (_shutdown || isShuttingDown || shutdownToken.IsCancellationRequested) &&
                exitCode == 1 &&
                (string.IsNullOrWhiteSpace(errorOutput) ||
                 errorOutput.IndexOf("no error output", StringComparison.OrdinalIgnoreCase) >= 0);

            if (emptyKilledOnShutdown)
            {
                LogLine("[SHUTDOWN] Polling process terminated during shutdown.", append: true, level: "SHUTDOWN");
                return;
            }

            string cleanErr = string.IsNullOrWhiteSpace(errorOutput) ? "(no error output)" : errorOutput.Trim();
            LogError($"[SVN Polling Error] SVN Error (Code {exitCode}): {cleanErr}");
        }

        public static void LogException(Exception ex, bool append = true, string level = "EXCEPTION")
        {
            if (_shutdown || ex == null) return;

            var sb = new StringBuilder();
            sb.AppendLine($"<color=#FF0000><b>[{level}] {ex.GetType().Name}:</b> {ex.Message}</color>");

            if (ex.TargetSite != null)
                sb.AppendLine($"<color=#FFAA00><b>Target:</b> {ex.TargetSite.DeclaringType?.Name}.{ex.TargetSite.Name}</color>");

            sb.AppendLine($"<color=88CCFF>{ex.StackTrace}</color>");

            Exception inner = ex.InnerException;
            int depth = 1;
            while (inner != null && depth <= 5)
            {
                sb.AppendLine($"<color=#FF9900><b>[INNER {depth}] {inner.GetType().Name}:</b> {inner.Message}</color>");
                sb.AppendLine($"<color=88CCFF>{inner.StackTrace}</color>");
                inner = inner.InnerException;
                depth++;
            }

            LogLine(sb.ToString(), append, level);
        }

        public static void UpdateUIField(
            TextMeshProUGUI uiField,
            string content,
            string logLabel = "UI",
            bool append = false)
        {
            if (_shutdown || uiField == null || string.IsNullOrWhiteSpace(content))
                return;

            content = NormalizeForDisplay(content);

            string cleanContent = StripRichText(content);
            if (!string.IsNullOrEmpty(cleanContent))
                EnqueueFileLog(cleanContent, logLabel);

            if (!append)
            {
                string replacement = content.TrimEnd('\n', '\r') + "\n";
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (_shutdown || uiField == null) return;
                    uiField.text = replacement;
                });
                return;
            }

            lock (_fieldLock)
            {
                if (_shutdown) return;

                if (!_fieldBuffers.TryGetValue(uiField, out var buffer))
                {
                    buffer = new StringBuilder(1024);
                    _fieldBuffers[uiField] = buffer;
                }

                buffer.Append(content.TrimEnd('\n', '\r')).Append('\n');
            }

            if (Interlocked.CompareExchange(ref _fieldFlushQueued, 1, 0) == 0)
                UnityMainThreadDispatcher.Enqueue(FlushFieldBuffers);
        }

        private static void FlushFieldBuffers()
        {
            List<(TextMeshProUGUI field, string chunk)> chunks = null;
            List<TextMeshProUGUI> dead = null;

            lock (_fieldLock)
            {
                Interlocked.Exchange(ref _fieldFlushQueued, 0);

                foreach (var kvp in _fieldBuffers)
                {
                    if (kvp.Key == null)
                    {
                        (dead ??= new List<TextMeshProUGUI>()).Add(kvp.Key);
                        continue;
                    }

                    if (kvp.Value.Length == 0) continue;

                    (chunks ??= new List<(TextMeshProUGUI, string)>()).Add((kvp.Key, kvp.Value.ToString()));
                    kvp.Value.Clear();
                }

                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                        _fieldBuffers.Remove(dead[i]);
                }
            }

            if (_shutdown || chunks == null) return;

            for (int i = 0; i < chunks.Count; i++)
            {
                var entry = chunks[i];
                try
                {
                    if (entry.field != null)
                        AppendFieldChunk(entry.field, entry.chunk);
                }
                catch
                {
                    // Ignore destroyed TMP objects during scene unload.
                }
            }
        }

        private static void AppendFieldChunk(TextMeshProUGUI field, string chunk)
        {
            if (field == null || string.IsNullOrEmpty(chunk)) return;

            string current = field.text;
            string combined = string.IsNullOrEmpty(current)
                ? chunk
                : current.TrimEnd('\n', '\r') + "\n" + chunk;

            field.text = TrimLeadingLines(combined, MaxFieldLines);
        }

        private static string TrimLeadingLines(string text, int maxLines)
        {
            if (string.IsNullOrEmpty(text) || maxLines <= 0) return string.Empty;

            int totalLines = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n')
                    totalLines++;
            }

            if (text[text.Length - 1] == '\n')
                totalLines--;

            if (totalLines <= maxLines)
                return text;

            int linesToSkip = totalLines - maxLines;
            int index = 0;
            int skipped = 0;

            while (skipped < linesToSkip && index < text.Length)
            {
                int nl = text.IndexOf('\n', index);
                if (nl < 0)
                    return string.Empty;

                index = nl + 1;
                skipped++;
            }

            return index < text.Length ? text.Substring(index) : string.Empty;
        }

        private static void ScheduleFlush()
        {
            if (_shutdown) return;

            lock (_timerLock)
            {
                if (_shutdown || _flushScheduled) return;
                _flushScheduled = true;

                if (_flushTimer == null)
                {
                    _flushTimer = new Timer(_ =>
                    {
                        if (_shutdown) return;
                        UnityMainThreadDispatcher.Enqueue(Flush);
                    }, null, FlushDelayMs, Timeout.Infinite);
                }
                else
                {
                    try { _flushTimer.Change(FlushDelayMs, Timeout.Infinite); }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        private static void Flush()
        {
            lock (_timerLock) _flushScheduled = false;
            if (_shutdown) return;

            List<string> linesToAdd;
            lock (_bufferLock)
            {
                if (_buffer.Count == 0) return;
                linesToAdd = new List<string>(_buffer);
                _buffer.Clear();
            }

            AppendToLog(linesToAdd);
            SetLogText(BuildCurrentText(), scroll: true);
        }

        public static void FlushImmediate(string singleMessage = null, bool clear = false)
        {
            if (_shutdown) return;

            singleMessage = NormalizeForDisplay(singleMessage);

            lock (_timerLock)
            {
                try { _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
                _flushScheduled = false;
            }

            string single = singleMessage;
            bool doClear = clear;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;

                if (doClear)
                {
                    lock (_bufferLock)
                    {
                        _buffer.Clear();
                        _allLines.Clear();
                        _fullLogBuilder.Clear();

                        if (!string.IsNullOrEmpty(single))
                        {
                            _allLines.Enqueue(single);
                            _fullLogBuilder.AppendLine(single);
                        }
                    }

                    SetLogText(BuildCurrentText(), scroll: false);
                    return;
                }

                List<string> pending;
                lock (_bufferLock)
                {
                    pending = new List<string>(_buffer);
                    _buffer.Clear();
                }

                if (!string.IsNullOrEmpty(single))
                    pending.Add(single);

                AppendToLog(pending);
                SetLogText(BuildCurrentText(), scroll: true);
            });
        }

        private static void FlushBufferToMemoryOnly()
        {
            List<string> pending;
            lock (_bufferLock)
            {
                if (_buffer.Count == 0) return;
                pending = new List<string>(_buffer);
                _buffer.Clear();
            }

            AppendToLog(pending);
        }

        private static void AppendToLog(List<string> linesToAdd)
        {
            if (linesToAdd == null || linesToAdd.Count == 0) return;

            lock (_bufferLock)
            {
                int count = linesToAdd.Count;
                for (int i = 0; i < count; i++)
                {
                    string line = linesToAdd[i];
                    _allLines.Enqueue(line);
                    _fullLogBuilder.AppendLine(line);
                }

                int total = _allLines.Count;
                if (total > MaxUILines + TrimBatch)
                {
                    int excess = total - MaxUILines;
                    for (int i = 0; i < excess; i++)
                        _allLines.Dequeue();

                    _fullLogBuilder.Clear();
                    int targetCapacity = Math.Min(_allLines.Count * 96, 256 * 1024);
                    if (_fullLogBuilder.Capacity < targetCapacity)
                        _fullLogBuilder.Capacity = targetCapacity;

                    foreach (string l in _allLines)
                        _fullLogBuilder.AppendLine(l);
                }
            }
        }

        private static string BuildCurrentText()
        {
            lock (_bufferLock)
                return _fullLogBuilder.ToString();
        }

        private static void SetLogText(string text, bool scroll)
        {
            if (_shutdown) return;

            SVNUI ui = SVNUI.Instance;
            if (ui == null || ui.LogText == null) return;

            ui.LogText.text = text;

            if (scroll && ui.LogScrollRect != null)
                ui.LogScrollRect.verticalNormalizedPosition = 0f;
        }

        public static void ShowNotification(string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            LogLine($"<color=blue>[NOTIFY]</color> {message}");

            string uiMessage = message;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;
                SVNUI ui = SVNUI.Instance;
                if (ui == null) return;
                ui.ShowNotificationWithTimer(uiMessage, DefaultNotificationDuration);
            });
        }

        public static void LogTooltip(string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            string uiMessage = message;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;
                SVNUI ui = SVNUI.Instance;
                if (ui == null || ui.TooltipText == null) return;
                ui.TooltipText.text = $"<color=#CCCCCC>{uiMessage}</color>";
            });
        }

        public static void ClearTooltip()
        {
            if (_shutdown) return;
            if (Interlocked.CompareExchange(ref _clearTooltipQueued, 1, 0) == 1)
                return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                Interlocked.Exchange(ref _clearTooltipQueued, 0);
                if (_shutdown) return;

                SVNUI ui = SVNUI.Instance;
                if (ui == null || ui.TooltipText == null) return;
                ui.TooltipText.text = string.Empty;
            });
        }

        public static void LogCheckoutConsole(string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            string cleanMessage = StripRichText(message);
            if (!string.IsNullOrEmpty(cleanMessage))
                EnqueueFileLog(cleanMessage, "CHECKOUT");

            string uiMessage = message;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;
                SVNUI ui = SVNUI.Instance;
                if (ui == null || ui.CheckoutedFilesText == null) return;
                ui.CheckoutedFilesText.text = uiMessage;
            });
        }

        public static void LogRaw(string message)
        {
            FlushImmediate(NormalizeForDisplay(message), clear: true);
        }

        public static void Shutdown()
        {
            if (_shutdown) return;
            _shutdown = true;

            DisableGlobalExceptionHandling();

            lock (_timerLock)
            {
                try { _flushTimer?.Dispose(); } catch { }
                _flushTimer = null;
                _flushScheduled = false;
            }

            FlushBufferToMemoryOnly();

            lock (_fieldLock)
            {
                _fieldBuffers.Clear();
            }

            Interlocked.Exchange(ref _fieldFlushQueued, 0);
            Interlocked.Exchange(ref _clearTooltipQueued, 0);

            CancellationTokenSource flushCts;
            Task activeFlush;
            lock (_fileFlushLock)
            {
                flushCts = _fileFlushCts;
                _fileFlushCts = null;
                activeFlush = _fileFlushTask;
                _fileFlushTask = null;
            }

            try { flushCts?.Cancel(); } catch { }

            if (activeFlush != null)
            {
                try { activeFlush.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
            }

            try { DrainFileQueue(finalFlush: true); } catch { }
            try { flushCts?.Dispose(); } catch { }

            try { SVNLogger.Shutdown(); } catch { }
        }

        public static void LogToOutput(string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            string uiMessage = message;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;
                SVNUI ui = SVNUI.Instance;
                if (ui == null || ui.OutputText == null) return;
                ui.OutputText.text = uiMessage;
            });
        }

        public static void LogErrorToOutput(string message)
        {
            if (_shutdown || string.IsNullOrWhiteSpace(message)) return;

            message = NormalizeForDisplay(message);
            string formattedMessage = message.StartsWith("<color=", StringComparison.Ordinal)
                ? message
                : $"<color=#FF9900>{message}</color>";

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;
                SVNUI ui = SVNUI.Instance;
                if (ui == null || ui.OutputText == null) return;
                ui.OutputText.text = formattedMessage;
            });
        }

        public static void TraceBar(string source, string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
            string line = $"<color=white>[{timestamp}][BAR:{source}] {message}</color>";

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;
                AppendToLog(new List<string> { line });
                SetLogText(BuildCurrentText(), scroll: true);
            });
        }

        public static void ClearConsole()
        {
            if (_shutdown) return;

            lock (_timerLock)
            {
                try { _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
                _flushScheduled = false;
            }

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_shutdown) return;

                lock (_bufferLock)
                {
                    _buffer.Clear();
                    _allLines.Clear();
                    _fullLogBuilder.Clear();
                }

                SVNUI ui = SVNUI.Instance;
                if (ui != null && ui.LogText != null)
                    ui.LogText.text = string.Empty;
            });
        }
    }
}
