using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

namespace SVN.Core
{
    public static class SVNLogger
    {
        private static string logFilePath;
        private static volatile bool initialized;
        private static readonly object FileLock = new object();

        // Limit rozmiaru pliku sesji: rotacja przy starcie oraz w trakcie pracy.
        private const long MaxLogSizeBytes = 8 * 1024 * 1024; // 8 MB

        public static void Initialize()
        {
            bool justInitialized = false;

            lock (FileLock)
            {
                if (initialized) return;

                try
                {
                    string folderPath = SVNPrefs.PersistentDataPath;
                    if (string.IsNullOrWhiteSpace(folderPath))
                        folderPath = Application.persistentDataPath;

                    Directory.CreateDirectory(folderPath);
                    logFilePath = Path.Combine(folderPath, "svn_session.log");

                    RotateLogFileLocked(logFilePath);

                    var header = new StringBuilder(256);
                    header.Append("=== SVN SESSION LOG START: ")
                          .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                          .AppendLine(" ===");
                    header.Append("OS: ").AppendLine(SystemInfo.operatingSystem);
                    header.Append("Path: ").AppendLine(Application.dataPath);
                    header.AppendLine();

                    File.WriteAllText(logFilePath, header.ToString(), Encoding.UTF8);

                    Application.logMessageReceived -= HandleUnityLog;
                    Application.logMessageReceived += HandleUnityLog;
                    initialized = true;
                    justInitialized = true;
                }
                catch (Exception e)
                {
                    initialized = false;
                    Debug.LogWarning($"[SVNLogger] Init failed: {e.Message}");
                }
            }

            if (justInitialized && !SVNLogBridge.IsShuttingDown)
            {
                try { SVNLogBridge.LogToOutput("<color=green>[SVN] Logger initialized successfully.</color>"); }
                catch { }
            }
        }

        public static void Shutdown()
        {
            lock (FileLock)
            {
                if (!initialized) return;
                initialized = false;
                try { Application.logMessageReceived -= HandleUnityLog; } catch { }
            }
        }

        private static void HandleUnityLog(string logString, string stackTrace, LogType type)
        {
            if (!initialized || SVNLogBridge.IsShuttingDown) return;

            string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string cleanMessage = StripRichText(logString);

            var sb = new StringBuilder(cleanMessage.Length + 64);
            sb.Append('[').Append(timestamp).Append("] [").Append(type).Append("] ").AppendLine(cleanMessage);

            if ((type == LogType.Error || type == LogType.Exception) && !string.IsNullOrEmpty(stackTrace))
            {
                sb.Append("ST: ").AppendLine(stackTrace);
            }

            AppendLine(sb.ToString());
        }

        public static void OpenLogFolder()
        {
            try
            {
                string folderPath = !string.IsNullOrEmpty(logFilePath)
                    ? Path.GetDirectoryName(logFilePath)
                    : SVNPrefs.PersistentDataPath;

                if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                    return;

                string uri = new Uri(folderPath + Path.DirectorySeparatorChar).AbsoluteUri;
                Application.OpenURL(uri);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SVNLogger] OpenLogFolder failed: {e.Message}");
            }
        }

        public static void LogToFile(string message, string tag)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            if (!initialized)
            {
                Initialize();
                if (!initialized) return;
            }

            string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string safeTag = string.IsNullOrWhiteSpace(tag) ? "LOG" : StripRichText(tag);
            string safeMessage = StripRichText(message);

            AppendLine($"[{timestamp}] [{safeTag}] {safeMessage}\n");
        }

        private static void AppendLine(string logEntry)
        {
            if (string.IsNullOrEmpty(logEntry)) return;

            try
            {
                lock (FileLock)
                {
                    if (!initialized || string.IsNullOrEmpty(logFilePath)) return;

                    RotateIfNeededLocked(logFilePath, Encoding.UTF8.GetByteCount(logEntry));
                    File.AppendAllText(logFilePath, logEntry, Encoding.UTF8);
                }
            }
            catch { }
        }

        private static void RotateIfNeededLocked(string path, int incomingBytes)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) return;

                if (info.Length + incomingBytes > MaxLogSizeBytes)
                {
                    RotateLogFileLocked(path);
                }
            }
            catch { }
        }

        private static void RotateLogFileLocked(string path)
        {
            try
            {
                if (!File.Exists(path)) return;

                string prev = path + ".1";
                if (File.Exists(prev)) File.Delete(prev);
                File.Move(path, prev);
            }
            catch { }
        }

        private static string StripRichText(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;

            int firstLt = input.IndexOf('<');
            if (firstLt < 0) return input;

            var sb = new StringBuilder(input.Length);
            int i = 0;
            while (i < input.Length)
            {
                if (input[i] == '<')
                {
                    int closeIdx = input.IndexOf('>', i + 1);
                    if (closeIdx >= 0)
                    {
                        i = closeIdx + 1;
                        continue;
                    }
                }

                sb.Append(input[i]);
                i++;
            }

            return sb.ToString();
        }
    }
}
