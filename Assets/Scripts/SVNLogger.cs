using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    // Zapis do pliku wylacznie na watku tla.
    //
    // Poprzednia wersja: HandleUnityLog lecial na main threadzie
    // (Application.logMessageReceived) i robil lock + File.AppendAllText
    // synchronicznie dla KAZDEGO logu Unity. Do tego main thread czekal
    // na FileLock, gdy watek tla zapisywal duza paczke z bridge'a.
    // Klikniecie generujace kilka Debug.Logow = dyskowe IO na main
    // threadzie = chwilowe zawieszenie aplikacji.
    //
    // Teraz main thread tylko wrzuca wpis do kolejki. Jeden writer
    // w tle robi setup pliku, rotacje i zapis paczkami.
    public static class SVNLogger
    {
        private static string logFilePath;
        private static volatile bool initialized;
        private static volatile bool _stopping;

        private const long MaxLogSizeBytes = 8 * 1024 * 1024; // 8 MB
        private const int MaxBatchEntries = 512;

        private static readonly ConcurrentQueue<string> _queue =
            new ConcurrentQueue<string>();
        private static readonly SemaphoreSlim _signal = new SemaphoreSlim(0);
        private static Task _writerTask;
        private static readonly object _writerLock = new object();

        public static void Initialize()
        {
            if (initialized) return;

            string folderPath;
            try
            {
                folderPath = SVNPrefs.PersistentDataPath;
                if (string.IsNullOrWhiteSpace(folderPath))
                    folderPath = Application.persistentDataPath;
            }
            catch
            {
                return;
            }

            lock (_writerLock)
            {
                if (initialized) return;

                logFilePath = Path.Combine(folderPath, "svn_session.log");
                _stopping = false;
                initialized = true;

                Application.logMessageReceived -= HandleUnityLog;
                Application.logMessageReceived += HandleUnityLog;

                // Setup pliku i caly zapis na watku tla, nie w Awake.
                _writerTask = Task.Run(() => WriterLoop(folderPath));
            }

            if (!SVNLogBridge.IsShuttingDown)
            {
                try { SVNLogBridge.LogToOutput("<color=green>[SVN] Logger initialized successfully.</color>"); }
                catch { }
            }
        }

        public static void Shutdown()
        {
            if (!initialized) return;
            initialized = false;
            _stopping = true;

            try { Application.logMessageReceived -= HandleUnityLog; } catch { }

            // Budzimy writera, zeby dopisal kolejke i sie zakonczyl.
            // NIE czekamy na niego: zamkniecie aplikacji ma byc natychmiast.
            try { _signal.Release(); } catch { }
        }

        private static void HandleUnityLog(string logString, string stackTrace, LogType type)
        {
            if (!initialized || SVNLogBridge.IsShuttingDown) return;

            // Tylko kolejka. Formatowanie i StripRichText robi writer.
            string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string entry = "[" + timestamp + "] [" + type + "] " + logString;

            if ((type == LogType.Error || type == LogType.Exception) &&
                !string.IsNullOrEmpty(stackTrace))
            {
                entry += "\nST: " + stackTrace;
            }

            Enqueue(entry);
        }

        public static void LogToFile(string message, string tag)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(message)) return;

            if (!initialized)
            {
                Initialize();
                if (!initialized) return;
            }

            string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            string safeTag = string.IsNullOrWhiteSpace(tag) ? "LOG" : tag;

            Enqueue("[" + timestamp + "] [" + safeTag + "] " + message);
        }

        private static void Enqueue(string entry)
        {
            if (string.IsNullOrEmpty(entry)) return;
            _queue.Enqueue(entry);
            try { _signal.Release(); } catch { }
        }

        private static void WriterLoop(string folderPath)
        {
            long currentSize = 0;

            try
            {
                Directory.CreateDirectory(folderPath);
                RotateLogFile(logFilePath);

                var header = new StringBuilder(256);
                header.Append("=== SVN SESSION LOG START: ")
                      .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))
                      .AppendLine(" ===");
                header.AppendLine();
                File.WriteAllText(logFilePath, header.ToString(), Encoding.UTF8);
                currentSize = Encoding.UTF8.GetByteCount(header.ToString());
            }
            catch
            {
                return;
            }

            var batch = new StringBuilder(8192);

            while (true)
            {
                _signal.Wait();

                batch.Clear();
                int count = 0;

                while (count < MaxBatchEntries && _queue.TryDequeue(out string entry))
                {
                    batch.AppendLine(StripRichText(entry));
                    count++;
                }

                if (batch.Length > 0)
                {
                    try
                    {
                        string text = batch.ToString();
                        int bytes = Encoding.UTF8.GetByteCount(text);

                        if (currentSize + bytes > MaxLogSizeBytes)
                        {
                            RotateLogFile(logFilePath);
                            currentSize = 0;
                        }

                        File.AppendAllText(logFilePath, text, Encoding.UTF8);
                        currentSize += bytes;
                    }
                    catch { }
                }

                if (_stopping && _queue.IsEmpty)
                    return;
            }
        }

        private static void RotateLogFile(string path)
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
