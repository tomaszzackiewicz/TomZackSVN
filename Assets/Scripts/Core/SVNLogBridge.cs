using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using TMPro;
using UnityEngine;

namespace SVN.Core
{
    // Zasada tej wersji: main thread robi co najwyzej JEDNA ciezka
    // operacje TMP na klatke, a wszystko, co da sie zlozyc w jedno,
    // jest skladane.
    //
    // Poprzednia wersja zamrazala aplikacje przy kliknieciu, bo:
    // 1. LogToOutput kolejkowal osobna akcje dispatchera na kazdy log,
    //    kazda ustawiala OutputText.text od nowa.
    // 2. UpdateUIField append:false kolejkowal kazda podmiane osobno.
    //    Klikniecie odswiezajace drzewo, statystyki i output wykonywalo
    //    kilka pelnych przebudow TMP w jednej klatce.
    // 3. Flush logu przy 10 liniach albo bledzie robil od razu
    //    LogText.text = caly log (500 linii, rich text) na main threadzie.
    // 4. TraceBar robil to samo przy KAZDYM wywolaniu.
    // 5. UpdateUIField logowal cala tresc pola do pliku, wiec podmiana
    //    drzewa oznaczala StripRichText i kopiowanie calego drzewa
    //    na watku wywolujacego.
    //
    // Teraz: pending output/tooltip/checkout/notyfikacja trzymaja tylko
    // najnowsza wartosc, podmiany pol tylko najnowsza per pole, linie
    // logu skladaja sie w tle i odswiezaja UI co 250 ms, a FlushOneUiWork
    // wykonuje jedna ciezka operacje i oddaje klatke.
    public static class SVNLogBridge
    {
        private const float DefaultNotificationDuration = 5f;
        private const int LogFlushDelayMs = 250;
        private const int ErrorFlushDelayMs = 50;

        private const int MaxUILines = 500;
        private const int TrimBatch = 50;
        private const int MaxFieldLines = 400;
        private const int MaxFileLoggedFieldChars = 2000;

        private static volatile bool _shutdown;
        private static bool _globalHandlingEnabled;
        [ThreadStatic] private static bool _inGlobalHandler;

        // --- Model logu (dostep pod _bufferLock, budowa tekstu w tle) ---
        private static readonly object _bufferLock = new object();
        private static readonly List<string> _pendingLogLines = new List<string>();
        private static readonly Queue<string> _allLines =
            new Queue<string>(MaxUILines + TrimBatch + 8);
        private static readonly StringBuilder _fullLogBuilder =
            new StringBuilder(16 * 1024);
        private static string _cachedLogText = string.Empty;
        private static bool _logTextDirty;
        private static bool _logRefreshPending;
        private static bool _logScrollPending;

        private static readonly object _timerLock = new object();
        private static Timer _logFlushTimer;
        private static bool _logFlushScheduled;

        // --- Pending UI (dostep pod _uiLock, tylko najnowsze wartosci) ---
        private sealed class FieldState
        {
            public string Replacement;
            public bool HasReplacement;
            public readonly StringBuilder AppendBuffer = new StringBuilder(1024);
            public bool HasAppend;
            public bool Queued;
        }

        private static readonly object _uiLock = new object();
        private static readonly Dictionary<TextMeshProUGUI, FieldState> _fieldStates =
            new Dictionary<TextMeshProUGUI, FieldState>();
        private static readonly Queue<TextMeshProUGUI> _fieldOrder =
            new Queue<TextMeshProUGUI>();

        private static string _pendingOutput;
        private static bool _hasPendingOutput;
        private static string _pendingTooltip;
        private static bool _hasPendingTooltip;
        private static string _pendingCheckout;
        private static bool _hasPendingCheckout;
        private static string _pendingNotification;
        private static bool _hasPendingNotification;

        private static int _uiFlushQueued;

        public static bool IsShuttingDown => _shutdown;

#if UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetDomainState()
        {
            Shutdown();

            lock (_bufferLock)
            {
                _pendingLogLines.Clear();
                _allLines.Clear();
                _fullLogBuilder.Clear();
                _cachedLogText = string.Empty;
                _logTextDirty = false;
                _logRefreshPending = false;
                _logScrollPending = false;
            }

            lock (_uiLock)
            {
                _fieldStates.Clear();
                _fieldOrder.Clear();
                _pendingOutput = null;
                _hasPendingOutput = false;
                _pendingTooltip = null;
                _hasPendingTooltip = false;
                _pendingCheckout = null;
                _hasPendingCheckout = false;
                _pendingNotification = null;
                _hasPendingNotification = false;
            }

            lock (_timerLock)
            {
                _logFlushTimer = null;
                _logFlushScheduled = false;
            }

            _uiFlushQueued = 0;
            _globalHandlingEnabled = false;
            _shutdown = false;
        }
#endif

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

        private static void EnqueueFileLog(string text, string level)
        {
            if (string.IsNullOrEmpty(text) || _shutdown) return;
            try { SVNLogger.LogToFile(text, level ?? "INFO"); }
            catch { }
        }

        // ----------------------------------------------------------------
        // Globalne handlery wyjatkow
        // ----------------------------------------------------------------

        public static void EnableGlobalExceptionHandling()
        {
            if (_globalHandlingEnabled || _shutdown) return;

            Application.logMessageReceivedThreaded += HandleUnityLog;
            AppDomain.CurrentDomain.UnhandledException += HandleAppDomainException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException +=
                HandleUnobservedTaskException;

            _globalHandlingEnabled = true;
            LogLine("<color=#00FF99>[SVNLogBridge] Global exception handling enabled.</color>", true, "INFO");
        }

        public static void DisableGlobalExceptionHandling()
        {
            if (!_globalHandlingEnabled) return;

            Application.logMessageReceivedThreaded -= HandleUnityLog;
            AppDomain.CurrentDomain.UnhandledException -= HandleAppDomainException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException -=
                HandleUnobservedTaskException;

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

        private static void HandleUnobservedTaskException(
            object sender,
            System.Threading.Tasks.UnobservedTaskExceptionEventArgs e)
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

        // ----------------------------------------------------------------
        // Log glowny
        // ----------------------------------------------------------------

        public static void LogToFile(string message, string level = "INFO")
        {
            if (_shutdown || string.IsNullOrEmpty(message)) return;
            EnqueueFileLog(StripRichText(NormalizeForDisplay(message)), level);
        }

        public static void LogLine(string message, bool append = true, string level = "INFO")
        {
            if (_shutdown || string.IsNullOrWhiteSpace(message)) return;

            message = NormalizeForDisplay(message);

            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            string uiMessage = $"<color=blue>[{timestamp}]</color> {message}";

            EnqueueFileLog(StripRichText(message), level);

            if (!append)
            {
                FlushImmediate(uiMessage, clear: true);
                return;
            }

            bool urgent =
                string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "EXCEPTION", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "UNHANDLED_DOMAIN", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(level, "UNOBSERVED_TASK", StringComparison.OrdinalIgnoreCase);

            AddPendingLogLine(uiMessage, urgent);
        }

        private static void AddPendingLogLine(string uiLine, bool urgent)
        {
            lock (_bufferLock)
                _pendingLogLines.Add(uiLine);

            ScheduleLogFlush(urgent ? ErrorFlushDelayMs : LogFlushDelayMs);
        }

        private static void ScheduleLogFlush(int delayMs)
        {
            if (_shutdown) return;

            lock (_timerLock)
            {
                if (_shutdown) return;

                if (_logFlushTimer == null)
                {
                    _logFlushTimer = new Timer(_ => FlushLogLinesToModel(),
                        null, delayMs, Timeout.Infinite);
                    _logFlushScheduled = true;
                    return;
                }

                if (_logFlushScheduled && delayMs >= LogFlushDelayMs)
                    return;

                try
                {
                    _logFlushTimer.Change(delayMs, Timeout.Infinite);
                    _logFlushScheduled = true;
                }
                catch (ObjectDisposedException) { }
            }
        }

        // Watek timera: sklada linie w model i buduje gotowy string.
        // Main thread dostaje juz tylko przypisanie tekstu.
        private static void FlushLogLinesToModel()
        {
            lock (_timerLock)
                _logFlushScheduled = false;

            if (_shutdown) return;

            lock (_bufferLock)
            {
                if (_pendingLogLines.Count == 0) return;

                AppendToLogLocked(_pendingLogLines);
                _pendingLogLines.Clear();
                BuildCachedLogTextLocked();
                _logRefreshPending = true;
                _logScrollPending = true;
            }

            ScheduleUiFlush();
        }

        public static void FlushImmediate(string singleMessage = null, bool clear = false)
        {
            if (_shutdown) return;

            singleMessage = NormalizeForDisplay(singleMessage);

            lock (_bufferLock)
            {
                if (clear)
                {
                    _pendingLogLines.Clear();
                    _allLines.Clear();
                    _fullLogBuilder.Clear();

                    if (!string.IsNullOrEmpty(singleMessage))
                    {
                        _allLines.Enqueue(singleMessage);
                        _fullLogBuilder.AppendLine(singleMessage);
                    }

                    _logTextDirty = true;
                    _logScrollPending = false;
                }
                else
                {
                    if (_pendingLogLines.Count > 0)
                    {
                        AppendToLogLocked(_pendingLogLines);
                        _pendingLogLines.Clear();
                    }

                    if (!string.IsNullOrEmpty(singleMessage))
                    {
                        _allLines.Enqueue(singleMessage);
                        _fullLogBuilder.AppendLine(singleMessage);
                        _logTextDirty = true;
                    }

                    _logScrollPending = true;
                }

                BuildCachedLogTextLocked();
                _logRefreshPending = true;
            }

            ScheduleUiFlush();
        }

        private static void AppendToLogLocked(List<string> linesToAdd)
        {
            for (int i = 0; i < linesToAdd.Count; i++)
            {
                _allLines.Enqueue(linesToAdd[i]);
                _fullLogBuilder.AppendLine(linesToAdd[i]);
            }

            _logTextDirty = true;

            if (_allLines.Count > MaxUILines + TrimBatch)
            {
                int excess = _allLines.Count - MaxUILines;
                for (int i = 0; i < excess; i++)
                    _allLines.Dequeue();

                _fullLogBuilder.Clear();
                foreach (string line in _allLines)
                    _fullLogBuilder.AppendLine(line);
            }
        }

        private static void BuildCachedLogTextLocked()
        {
            if (!_logTextDirty) return;
            _cachedLogText = _fullLogBuilder.ToString();
            _logTextDirty = false;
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

            string cleanErr = string.IsNullOrWhiteSpace(errorOutput)
                ? "(no error output)"
                : errorOutput.Trim();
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

        public static void TraceBar(string source, string message)
        {
            if (_shutdown) return;

            // Przez bufor logu, nie osobna przebudowa calego LogText
            // przy kazdym wywolaniu.
            string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
            string line = $"<color=white>[{timestamp}][BAR:{source}] {NormalizeForDisplay(message)}</color>";
            EnqueueFileLog(StripRichText(line), "BAR");
            AddPendingLogLine(line, urgent: false);
        }

        public static void LogRaw(string message)
        {
            FlushImmediate(NormalizeForDisplay(message), clear: true);
        }

        public static void ClearConsole()
        {
            if (_shutdown) return;

            lock (_bufferLock)
            {
                _pendingLogLines.Clear();
                _allLines.Clear();
                _fullLogBuilder.Clear();
                _cachedLogText = string.Empty;
                _logTextDirty = false;
                _logRefreshPending = true;
                _logScrollPending = false;
            }

            ScheduleUiFlush();
        }

        // ----------------------------------------------------------------
        // Output, tooltip, checkout, notyfikacja: tylko najnowsza wartosc
        // ----------------------------------------------------------------

        public static void LogToOutput(string message)
        {
            if (_shutdown) return;

            lock (_uiLock)
            {
                _pendingOutput = NormalizeForDisplay(message);
                _hasPendingOutput = true;
            }

            ScheduleUiFlush();
        }

        public static void LogErrorToOutput(string message)
        {
            if (_shutdown || string.IsNullOrWhiteSpace(message)) return;

            message = NormalizeForDisplay(message);
            string formatted = message.StartsWith("<color=", StringComparison.Ordinal)
                ? message
                : $"<color=#FF9900>{message}</color>";

            lock (_uiLock)
            {
                _pendingOutput = formatted;
                _hasPendingOutput = true;
            }

            ScheduleUiFlush();
        }

        public static void ShowNotification(string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            LogLine($"<color=blue>[NOTIFY]</color> {message}");

            lock (_uiLock)
            {
                _pendingNotification = message;
                _hasPendingNotification = true;
            }

            ScheduleUiFlush();
        }

        public static void LogTooltip(string message)
        {
            if (_shutdown) return;

            lock (_uiLock)
            {
                _pendingTooltip = $"<color=#CCCCCC>{NormalizeForDisplay(message)}</color>";
                _hasPendingTooltip = true;
            }

            ScheduleUiFlush();
        }

        public static void ClearTooltip()
        {
            if (_shutdown) return;

            lock (_uiLock)
            {
                _pendingTooltip = string.Empty;
                _hasPendingTooltip = true;
            }

            ScheduleUiFlush();
        }

        public static void LogCheckoutConsole(string message)
        {
            if (_shutdown) return;

            message = NormalizeForDisplay(message);
            EnqueueFileLog(StripRichText(message), "CHECKOUT");

            lock (_uiLock)
            {
                _pendingCheckout = message;
                _hasPendingCheckout = true;
            }

            ScheduleUiFlush();
        }

        // ----------------------------------------------------------------
        // Pola UI: najnowsza podmiana per pole, append skladany w bufor
        // ----------------------------------------------------------------

        public static void UpdateUIField(
            TextMeshProUGUI uiField,
            string content,
            string logLabel = "UI",
            bool append = false)
        {
            if (_shutdown || uiField == null || string.IsNullOrWhiteSpace(content))
                return;

            content = NormalizeForDisplay(content);

            // Cale drzewo/statystyki nie ida do pliku logu. Wczesniej
            // StripRichText i kopia calego tekstu lecialy na watku
            // wywolujacego przy kazdym odswiezeniu.
            if (content.Length <= MaxFileLoggedFieldChars)
                EnqueueFileLog(StripRichText(content), logLabel);
            else
                EnqueueFileLog($"[{logLabel}] UI field updated ({content.Length} chars)", logLabel);

            lock (_uiLock)
            {
                if (!_fieldStates.TryGetValue(uiField, out var state))
                {
                    state = new FieldState();
                    _fieldStates[uiField] = state;
                }

                if (append)
                {
                    state.AppendBuffer.Append(content);
                    if (!content.EndsWith("\n", StringComparison.Ordinal))
                        state.AppendBuffer.Append('\n');
                    state.HasAppend = true;
                }
                else
                {
                    // Bez TrimEnd na duzym tekscie: to pelna kopia drzewa.
                    state.Replacement = content.EndsWith("\n", StringComparison.Ordinal)
                        ? content
                        : content + "\n";
                    state.HasReplacement = true;
                    state.AppendBuffer.Clear();
                    state.HasAppend = false;
                }

                if (!state.Queued)
                {
                    state.Queued = true;
                    _fieldOrder.Enqueue(uiField);
                }
            }

            ScheduleUiFlush();
        }

        // ----------------------------------------------------------------
        // Flush UI: jedna ciezka operacja TMP na klatke
        // ----------------------------------------------------------------

        private static void ScheduleUiFlush()
        {
            if (_shutdown) return;
            if (Interlocked.CompareExchange(ref _uiFlushQueued, 1, 0) == 0)
                UnityMainThreadDispatcher.Enqueue(FlushOneUiWork);
        }

        private static bool HasPendingUiWork()
        {
            lock (_uiLock)
            {
                if (_hasPendingOutput || _hasPendingTooltip ||
                    _hasPendingCheckout || _hasPendingNotification ||
                    _fieldOrder.Count > 0)
                    return true;
            }

            lock (_bufferLock)
                return _logRefreshPending;
        }

        private static void FlushOneUiWork()
        {
            Interlocked.Exchange(ref _uiFlushQueued, 0);
            if (_shutdown) return;

            bool didHeavyWork = false;

            // 1. Output: jedna przebudowa TMP.
            string output = null;
            bool hasOutput = false;

            lock (_uiLock)
            {
                if (_hasPendingOutput)
                {
                    output = _pendingOutput;
                    _pendingOutput = null;
                    _hasPendingOutput = false;
                    hasOutput = true;
                }
            }

            if (hasOutput)
            {
                SVNUI ui = SVNUI.Instance;
                if (ui != null && ui.OutputText != null)
                    ui.OutputText.text = output;
                didHeavyWork = true;
            }

            // 2. Jedno pole UI na klatke.
            if (!didHeavyWork)
                didHeavyWork = FlushOneField();

            // 3. Log glowny: string zbudowany juz w tle.
            if (!didHeavyWork)
            {
                string logText = null;
                bool scroll = false;
                bool hasLog = false;

                lock (_bufferLock)
                {
                    if (_logRefreshPending)
                    {
                        BuildCachedLogTextLocked();
                        logText = _cachedLogText;
                        scroll = _logScrollPending;
                        _logRefreshPending = false;
                        hasLog = true;
                    }
                }

                if (hasLog)
                {
                    SVNUI ui = SVNUI.Instance;
                    if (ui != null && ui.LogText != null)
                    {
                        ui.LogText.text = logText;

                        if (scroll && logText.Length > 0 && ui.LogScrollRect != null)
                            ui.LogScrollRect.verticalNormalizedPosition = 0f;
                    }
                    didHeavyWork = true;
                }
            }

            // 4. Tanie rzeczy razem, tylko gdy nie bylo ciezkiej pracy.
            if (!didHeavyWork)
            {
                string tooltip = null, checkout = null, notification = null;
                bool hasTooltip = false, hasCheckout = false, hasNotification = false;

                lock (_uiLock)
                {
                    if (_hasPendingTooltip)
                    {
                        tooltip = _pendingTooltip;
                        _pendingTooltip = null;
                        _hasPendingTooltip = false;
                        hasTooltip = true;
                    }

                    if (_hasPendingCheckout)
                    {
                        checkout = _pendingCheckout;
                        _pendingCheckout = null;
                        _hasPendingCheckout = false;
                        hasCheckout = true;
                    }

                    if (_hasPendingNotification)
                    {
                        notification = _pendingNotification;
                        _pendingNotification = null;
                        _hasPendingNotification = false;
                        hasNotification = true;
                    }
                }

                SVNUI ui = SVNUI.Instance;
                if (ui != null)
                {
                    if (hasTooltip && ui.TooltipText != null)
                        ui.TooltipText.text = tooltip;
                    if (hasCheckout && ui.CheckoutedFilesText != null)
                        ui.CheckoutedFilesText.text = checkout;
                    if (hasNotification)
                        ui.ShowNotificationWithTimer(notification, DefaultNotificationDuration);
                }
            }

            // Reszta w nastepnej klatce. Dispatcher bierze paczke akcji
            // na poczatku Update, wiec dopisana teraz akcja wykona sie
            // dopiero w kolejnej klatce i input zdazy sie przetworzyc.
            if (!_shutdown && HasPendingUiWork())
                ScheduleUiFlush();
        }

        private static bool FlushOneField()
        {
            TextMeshProUGUI field = null;
            string replacement = null;
            string appendChunk = null;
            bool hasReplacement = false;
            bool hasAppend = false;

            lock (_uiLock)
            {
                while (_fieldOrder.Count > 0)
                {
                    field = _fieldOrder.Dequeue();

                    if (field == null || !_fieldStates.TryGetValue(field, out var state))
                    {
                        field = null;
                        continue;
                    }

                    state.Queued = false;
                    hasReplacement = state.HasReplacement;
                    replacement = state.Replacement;
                    hasAppend = state.HasAppend;
                    appendChunk = hasAppend ? state.AppendBuffer.ToString() : null;

                    state.Replacement = null;
                    state.HasReplacement = false;
                    state.AppendBuffer.Clear();
                    state.HasAppend = false;
                    break;
                }
            }

            if (field == null || (!hasReplacement && !hasAppend))
                return false;

            try
            {
                if (hasAppend)
                {
                    string baseText = hasReplacement ? replacement : field.text;
                    string combined = string.IsNullOrEmpty(baseText)
                        ? appendChunk
                        : baseText.TrimEnd('\n', '\r') + "\n" + appendChunk;
                    field.text = TrimLeadingLines(combined, MaxFieldLines);
                }
                else
                {
                    field.text = replacement;
                }
            }
            catch
            {
                // Zniszczony obiekt TMP przy wyladowaniu sceny.
            }

            return true;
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

        // ----------------------------------------------------------------
        // Shutdown: bez czekania na cokolwiek
        // ----------------------------------------------------------------

        public static void Shutdown()
        {
            if (_shutdown) return;
            _shutdown = true;

            DisableGlobalExceptionHandling();

            lock (_timerLock)
            {
                try { _logFlushTimer?.Dispose(); } catch { }
                _logFlushTimer = null;
                _logFlushScheduled = false;
            }

            lock (_uiLock)
            {
                _fieldStates.Clear();
                _fieldOrder.Clear();
                _pendingOutput = null;
                _hasPendingOutput = false;
                _pendingTooltip = null;
                _hasPendingTooltip = false;
                _pendingCheckout = null;
                _hasPendingCheckout = false;
                _pendingNotification = null;
                _hasPendingNotification = false;
            }

            try { SVNLogger.Shutdown(); } catch { }
        }
    }
}
