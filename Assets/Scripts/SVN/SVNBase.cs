using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using TMPro;

namespace SVN.Core
{
    public abstract class SVNBase
    {
        private const int MaxConsoleLines = 400;
        private const int MaxConsoleBufferChars = 128 * 1024;

        private static readonly char[] ExtraInvalidPathChars = { '*', '?' };

        private static readonly Regex BannerRegex = new Regex(
            @"\*+\s*WARNING![\s\S]*?@{5,}",
            RegexOptions.IgnoreCase | RegexOptions.Compiled,
            TimeSpan.FromSeconds(2));

        private readonly object _consoleLock = new object();
        private readonly StringBuilder _consoleBuffer = new StringBuilder(1024);
        private int _consoleFlushQueued;

        public SVNManager svnManager;
        public SVNUI svnUI;

        private int _isProcessing;

        public bool IsProcessing
        {
            get => Volatile.Read(ref _isProcessing) != 0;
            set => Interlocked.Exchange(ref _isProcessing, value ? 1 : 0);
        }

        public bool TryStart() => Interlocked.CompareExchange(ref _isProcessing, 1, 0) == 0;

        public bool End() => Interlocked.Exchange(ref _isProcessing, 0) == 1;

        protected SVNBase(SVNUI ui, SVNManager manager)
        {
            if (ui == null)
                throw new ArgumentNullException(nameof(ui), $"{GetType().Name}: UI is NULL!");
            if (manager == null)
                throw new ArgumentNullException(nameof(manager), $"{GetType().Name}: Manager is NULL!");

            svnUI = ui;
            svnManager = manager;
        }

        protected string StripBanner(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            string cleaned;
            try
            {
                cleaned = BannerRegex.Replace(text, "");
            }
            catch (RegexMatchTimeoutException)
            {
                cleaned = text;
            }

            string[] lines = cleaned.Split(
                new[] { "\r\n", "\n", "\r" },
                StringSplitOptions.None);

            var finalLines = new List<string>(lines.Length);

            foreach (string line in lines)
            {
                string trimmed = line.Trim();

                if (trimmed.StartsWith("*****", StringComparison.Ordinal) ||
                    trimmed.StartsWith("@@@@@", StringComparison.Ordinal) ||
                    trimmed.EndsWith("*****", StringComparison.Ordinal) ||
                    trimmed.EndsWith("@@@@@", StringComparison.Ordinal))
                    continue;

                finalLines.Add(line);
            }

            return string.Join("\n", finalLines);
        }

        protected virtual TMP_Text GetConsole() => null;

        protected void Append(string msg, string color)
        {
            if (string.IsNullOrEmpty(msg) || SVNLogBridge.IsShuttingDown) return;

            bool shouldQueueFlush = false;

            lock (_consoleLock)
            {
                if (_consoleBuffer.Length + msg.Length + 32 > MaxConsoleBufferChars)
                {
                    int half = _consoleBuffer.Length / 2;
                    int cut = -1;
                    for (int i = 0; i < half; i++)
                    {
                        if (_consoleBuffer[i] == '\n') { cut = i + 1; break; }
                    }
                    if (cut > 0) _consoleBuffer.Remove(0, cut);
                    else _consoleBuffer.Clear();
                }

                _consoleBuffer.Append("<color=").Append(color).Append('>')
                              .Append(msg).AppendLine("</color>");

                if (_consoleFlushQueued == 0)
                {
                    _consoleFlushQueued = 1;
                    shouldQueueFlush = true;
                }
            }

            if (shouldQueueFlush)
                PostToMainThread(FlushConsoleBuffer);
        }

        private void FlushConsoleBuffer()
        {
            if (SVNLogBridge.IsShuttingDown)
            {
                lock (_consoleLock)
                {
                    _consoleBuffer.Clear();
                    _consoleFlushQueued = 0;
                }
                return;
            }

            TMP_Text console;
            try
            {
                console = GetConsole();
            }
            catch
            {
                console = null;
            }

            string chunk;
            lock (_consoleLock)
            {
                _consoleFlushQueued = 0;

                if (_consoleBuffer.Length == 0 || console == null)
                    return;

                chunk = _consoleBuffer.ToString();
                _consoleBuffer.Clear();
            }

            try
            {
                console.text += chunk;
                TrimConsole(console);
            }
            catch
            {
            }
        }

        private static void TrimConsole(TMP_Text console)
        {
            try
            {
                string text = console.text;
                if (string.IsNullOrEmpty(text)) return;

                int totalLines = 1;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\n')
                        totalLines++;
                }
                if (text[text.Length - 1] == '\n')
                    totalLines--;

                if (totalLines <= MaxConsoleLines) return;

                int linesToRemove = totalLines - MaxConsoleLines;
                int cutIndex = 0;
                for (int i = 0; i < linesToRemove; i++)
                {
                    int next = text.IndexOf('\n', cutIndex);
                    if (next < 0)
                    {
                        console.text = string.Empty;
                        return;
                    }
                    cutIndex = next + 1;
                }

                if (cutIndex <= 0 || cutIndex >= text.Length)
                {
                    console.text = string.Empty;
                    return;
                }

                // Jeśli przycięcie wypada wewnątrz otwartego tagu <color=...>, przesuń do kolejnego wiersza
                int openColor = text.LastIndexOf("<color=", cutIndex, StringComparison.OrdinalIgnoreCase);
                if (openColor >= 0)
                {
                    int closeColor = text.IndexOf('>', openColor);
                    if (closeColor < 0 || closeColor >= cutIndex)
                    {
                        int nextLine = text.IndexOf('\n', cutIndex);
                        cutIndex = nextLine >= 0 ? nextLine + 1 : text.Length;
                    }
                }

                console.text = cutIndex >= text.Length ? string.Empty : text.Substring(cutIndex);
            }
            catch
            {
            }
        }

        public void LogSuccess(string msg)
        {
            Append(msg, SVNColors.LogSuccess);
            if (!SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogToFile(msg, "MODULE");
        }

        public void LogWarning(string msg)
        {
            Append(msg, SVNColors.LogWarning);
            if (!SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogToFile(msg, "MODULE");
        }

        public void LogInfo(string msg) => Append(msg, SVNColors.LogInfo);

        public void LogErrorLocal(string msg)
        {
            Append(msg, SVNColors.LogError);
            if (!SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogError(msg);
        }

        protected string ResolveAndValidateKeyPath()
        {
            string keyPath = SvnRunner.KeyPath;
            if (string.IsNullOrWhiteSpace(keyPath))
            {
                keyPath = SVNManager.Instance?.CurrentKey;
                if (!string.IsNullOrWhiteSpace(keyPath) && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogToOutput("<color=yellow>[SVN]</color> Using fallback SSH key.");
            }

            if (string.IsNullOrWhiteSpace(keyPath)) return null;

            keyPath = keyPath.Trim().Trim('"').Trim();

            if (keyPath.StartsWith("~", StringComparison.Ordinal))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                keyPath = Path.Combine(home, keyPath.Substring(1).TrimStart('\\', '/'));
            }

            try { keyPath = Path.GetFullPath(keyPath); }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogErrorToOutput($"[SVN] Invalid SSH key path: {ex.Message}");
                return null;
            }

            if (!File.Exists(keyPath))
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogErrorToOutput($"[SVN] SSH key not found: {keyPath}");
                    SVNLogBridge.LogErrorToOutput("[SVN] Please verify the SSH key path in Settings.");
                }
                return null;
            }

            try
            {
                var fileInfo = new FileInfo(keyPath);
                if ((fileInfo.Attributes & FileAttributes.ReadOnly) != 0 && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogToOutput("<color=yellow>[SVN]</color> Warning: SSH key is marked as read-only.");
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogErrorToOutput($"[SVN] Cannot access SSH key: {ex.Message}");
                return null;
            }

            return keyPath;
        }

        protected string BuildSshConfigOption(string keyPath, bool allowInsecureHostKey = false)
        {
            if (string.IsNullOrWhiteSpace(keyPath)) return string.Empty;

            string normalizedKeyPath = keyPath.Replace("\\", "/");
            string hostKeyOption = allowInsecureHostKey
                ? (Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? "-o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL"
                    : "-o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null")
                : "-o StrictHostKeyChecking=accept-new";

            string sshCommand = $"ssh -i \"{normalizedKeyPath}\" {hostKeyOption}";
            return $" --config-option config:tunnels:ssh=\"{sshCommand}\"";
        }

        protected void HandleOperationException(Exception ex)
        {
            bool wasRunning = End();

            if (!SVNLogBridge.IsShuttingDown)
            {
                SVNLogBridge.LogErrorToOutput(
                    $"[SVN][{GetType().Name}] Unhandled operation exception:\n{ex}");
            }

            ShowError(ex?.Message ?? "Unknown error");

            if (!wasRunning && !SVNLogBridge.IsShuttingDown)
            {
                SVNLogBridge.LogErrorToOutput(
                    "[SVN] Note: processing flag was already clear — exception occurred " +
                    "outside active operation (or was already handled). No flag consumed.");
            }
        }

        protected virtual TextMeshProUGUI GetStatusText() => svnUI?.CheckoutStatusInfoText;

        protected void ShowError(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            PostToMainThread(() =>
            {
                if (SVNLogBridge.IsShuttingDown) return;

                var text = GetStatusText();
                if (text == null)
                {
                    SVNLogBridge.LogErrorToOutput($"[SVN][{GetType().Name}] {message}");
                    return;
                }

                SVNLogBridge.UpdateUIField(
                    text,
                    $"<color=#FFAA00>Error:</color> {message}",
                    "Checkout");
            });
        }

        protected bool IsValidSvnUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;

            return url.StartsWith("svn://", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                   url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        }

        protected bool TryValidatePath(string inputPath, out string fullPath)
        {
            fullPath = null;

            bool isWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;

            if (string.IsNullOrWhiteSpace(inputPath) ||
                inputPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                (isWindows && inputPath.IndexOfAny(ExtraInvalidPathChars) >= 0))
            {
                ShowError("Invalid destination path (empty or contains illegal characters).");
                return false;
            }

            try { fullPath = Path.GetFullPath(inputPath); }
            catch (Exception ex)
            {
                ShowError($"Invalid destination path: {ex.Message}");
                return false;
            }

            if (isWindows && HasReservedOrMalformedSegment(fullPath))
            {
                ShowError("Invalid destination path (reserved device name or trailing dot/space).");
                return false;
            }

            if (isWindows)
            {
                try
                {
                    string root = Path.GetPathRoot(fullPath);
                    if (!string.IsNullOrEmpty(root) && root.Length <= 3 && !root.StartsWith("\\\\", StringComparison.Ordinal))
                    {
                        var drive = new DriveInfo(root);
                        if (!drive.IsReady)
                        {
                            ShowError($"The drive {root} is not ready. Please choose a valid location.");
                            return false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                    {
                        SVNLogBridge.LogErrorToOutput(
                            $"[SVN] Drive check for '{fullPath}' skipped: {ex.Message}");
                    }
                }
            }

            return true;
        }

        private static bool HasReservedOrMalformedSegment(string fullPath)
        {
            string[] segments = fullPath.Replace('/', '\\').Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (segment.Length == 0) continue;

                if (i < 2 && fullPath.StartsWith("\\\\", StringComparison.Ordinal))
                    continue;

                if (segment.EndsWith(" ", StringComparison.Ordinal) ||
                    segment.EndsWith(".", StringComparison.Ordinal))
                    return true;

                string name = segment;
                int dot = segment.IndexOf('.');
                if (dot >= 0) name = segment.Substring(0, dot);

                if (name.Length == 3 || name.Length == 4)
                {
                    switch (name.ToUpperInvariant())
                    {
                        case "CON":
                        case "PRN":
                        case "AUX":
                        case "NUL":
                        case "COM1":
                        case "COM2":
                        case "COM3":
                        case "COM4":
                        case "COM5":
                        case "COM6":
                        case "COM7":
                        case "COM8":
                        case "COM9":
                        case "LPT1":
                        case "LPT2":
                        case "LPT3":
                        case "LPT4":
                        case "LPT5":
                        case "LPT6":
                        case "LPT7":
                        case "LPT8":
                        case "LPT9":
                            return true;
                    }
                }
            }
            return false;
        }

        protected void PostToMainThread(Action action)
        {
            if (action == null || SVNLogBridge.IsShuttingDown) return;

            try
            {
                UnityMainThreadDispatcher.EnsureExists();
                UnityMainThreadDispatcher.Enqueue(action);
            }
            catch
            {
            }
        }

        protected string FormatSize(long bytes)
        {
            if (bytes <= 0) return "0 B";
            string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int order = 0;
            while (size >= 1024.0 && order < suffixes.Length - 1)
            {
                order++;
                size /= 1024.0;
            }
            return $"{size:0.##} {suffixes[order]}";
        }
    }
}
