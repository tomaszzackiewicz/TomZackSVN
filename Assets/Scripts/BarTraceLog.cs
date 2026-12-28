using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public static class BarTraceLog
    {
        private static readonly string LogPath = Path.Combine(
            SVNPrefs.TemporaryCachePath,
            "SVN_Bar_Trace.log");

        private static readonly object _lock = new object();
        private static readonly Queue<string> _pending = new Queue<string>();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private static bool _initialized;
        private static bool _flushRunning;
        private static int _hooksRegistered;

        public static void Init()
        {
            EnsureHooksRegistered();

            string directory = Path.GetDirectoryName(LogPath);
            lock (_lock)
            {
                if (_initialized) return;
                _initialized = true;

                try
                {
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    File.WriteAllText(
                        LogPath,
                        $"=== SVN BAR TRACE LOG Started: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ==={Environment.NewLine}",
                        Utf8NoBom);
                }
                catch { }
            }
        }

        public static void Log(string source, string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            if (!_initialized) Init();

            string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{source}] {message}";

            lock (_lock)
            {
                _pending.Enqueue(line);

                if (!_flushRunning)
                {
                    _flushRunning = true;
                    _ = Task.Run(FlushLoop);
                }
            }
        }

        public static void Flush()
        {
            string payload = DequeueAllLocked();
            if (string.IsNullOrEmpty(payload)) return;

            WriteAppendSafe(payload);
        }

        private static async Task FlushLoop()
        {
            try
            {
                while (true)
                {
                    await Task.Delay(250).ConfigureAwait(false);

                    string payload;
                    lock (_lock)
                    {
                        if (_pending.Count == 0)
                        {
                            _flushRunning = false;
                            return;
                        }

                        payload = DequeueAllLockedInternal();
                    }

                    if (!string.IsNullOrEmpty(payload))
                        WriteAppendSafe(payload);
                }
            }
            catch
            {
                lock (_lock)
                {
                    _flushRunning = false;
                }
            }
        }

        public static void Clear()
        {
            EnsureHooksRegistered();
            string directory = Path.GetDirectoryName(LogPath);

            lock (_lock)
            {
                _pending.Clear();
                _initialized = true;

                try
                {
                    if (!string.IsNullOrEmpty(directory))
                        Directory.CreateDirectory(directory);

                    File.WriteAllText(
                        LogPath,
                        $"=== LOG CLEARED: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ==={Environment.NewLine}",
                        Utf8NoBom);
                }
                catch { }
            }
        }

        public static void OpenLog()
        {
            Flush();

            try
            {
                if (File.Exists(LogPath))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = LogPath,
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[BarTraceLog] Could not open log file: {ex.Message}. Path: {LogPath}");
            }
        }

        private static string DequeueAllLocked()
        {
            lock (_lock)
            {
                return DequeueAllLockedInternal();
            }
        }

        private static string DequeueAllLockedInternal()
        {
            int count = _pending.Count;
            if (count == 0) return null;

            var sb = new StringBuilder(count * 96);
            while (_pending.Count > 0)
                sb.AppendLine(_pending.Dequeue());

            return sb.ToString();
        }

        private static void WriteAppendSafe(string payload)
        {
            string directory = Path.GetDirectoryName(LogPath);
            try
            {
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                File.AppendAllText(LogPath, payload, Utf8NoBom);
            }
            catch { }
        }

        private static void EnsureHooksRegistered()
        {
            if (Interlocked.Exchange(ref _hooksRegistered, 1) == 1) return;

            try
            {
                Application.quitting += OnApplicationQuitting;
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }
            catch { }
        }

        private static void OnApplicationQuitting() => Flush();

        private static void OnProcessExit(object sender, EventArgs e) => Flush();
    }
}
