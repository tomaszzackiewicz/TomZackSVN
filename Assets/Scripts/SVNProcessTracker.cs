using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine;

#if UNITY_EDITOR
using UnityEditor;
#endif

namespace SVN.Core
{
    public static class SvnProcessTracker
    {
        private static readonly object LockObject = new object();
        private static readonly HashSet<Process> ActiveProcesses = new HashSet<Process>();
        private static readonly Dictionary<Process, EventHandler> ExitedHandlers = new Dictionary<Process, EventHandler>();
        private static readonly List<Process> DeadBuffer = new List<Process>(16);

        private static int _killAllInProgress;
        private static int _shuttingDown;

#if UNITY_EDITOR
        [InitializeOnLoadMethod]
        private static void InitEditorQuitHook()
        {
            EditorApplication.quitting -= OnEditorQuitting;
            EditorApplication.quitting += OnEditorQuitting;

            AppDomain.CurrentDomain.DomainUnload -= OnDomainUnload;
            AppDomain.CurrentDomain.DomainUnload += OnDomainUnload;
        }

        private static void OnEditorQuitting() => KillAll();
        private static void OnDomainUnload(object sender, EventArgs e) => KillAll();
#else
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InitRuntimeQuitHook()
        {
            Application.quitting -= OnApplicationQuitting;
            Application.quitting += OnApplicationQuitting;
        }

        private static void OnApplicationQuitting() => KillAll();
#endif

        public static void Register(Process process)
        {
            if (process == null)
                return;

            if (Volatile.Read(ref _killAllInProgress) == 1 || Volatile.Read(ref _shuttingDown) == 1)
                return;

            try
            {
                if (process.HasExited)
                    return;
            }
            catch
            {
                return;
            }

            EventHandler handler = (_, __) => Unregister(process);

            lock (LockObject)
            {
                if (Volatile.Read(ref _killAllInProgress) == 1 || Volatile.Read(ref _shuttingDown) == 1)
                    return;

                if (!ActiveProcesses.Add(process))
                    return;

                ExitedHandlers[process] = handler;
            }

            try
            {
                process.EnableRaisingEvents = true;
                process.Exited += handler;
            }
            catch (Exception ex)
            {
                Unregister(process);
                LogErrorSafe($"[SVN Tracker] Register failed: {ex.Message}");
            }
        }

        public static void Unregister(Process process)
        {
            if (process == null)
                return;

            EventHandler handler = null;

            lock (LockObject)
            {
                ActiveProcesses.Remove(process);
                if (ExitedHandlers.TryGetValue(process, out handler))
                    ExitedHandlers.Remove(process);
            }

            if (handler != null)
            {
                try { process.Exited -= handler; }
                catch { }
            }
        }

        public static void Kill(Process process)
        {
            if (process == null)
                return;

            try
            {
                KillTree(process);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SvnProcessTracker] Kill error: {ex.Message}");
            }
            finally
            {
                Unregister(process);
            }
        }

        private static void KillTree(Process process)
        {
            if (process == null)
                return;

            int pid = 0;

            try
            {
                if (process.HasExited)
                    return;

                pid = process.Id;
            }
            catch (InvalidOperationException) { return; }
            catch (System.ComponentModel.Win32Exception) { return; }

            if (pid <= 0)
                return;

            try
            {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                using (var killer = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill",
                    Arguments = $"/PID {pid} /T /F",
                    CreateNoWindow = true,
                    UseShellExecute = false
                }))
                {
                    killer?.WaitForExit(200);
                }

                bool exited = false;
                try { exited = process.HasExited; }
                catch { exited = true; }

                if (!exited)
                {
                    try { process.Kill(); }
                    catch { }
                }
#else
                try { process.Kill(entireProcessTree: true); }
                catch { process.Kill(); }
#endif
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SvnProcessTracker] KillTree error: {ex.Message}");
            }
        }

        public static void KillAll()
        {
            Volatile.Write(ref _shuttingDown, 1);

            if (Interlocked.CompareExchange(ref _killAllInProgress, 1, 0) != 0)
                return;

            try
            {
                Process[] processesToKill;
                EventHandler[] handlersToDetach;

                lock (LockObject)
                {
                    if (ActiveProcesses.Count == 0)
                        return;

                    processesToKill = new Process[ActiveProcesses.Count];
                    ActiveProcesses.CopyTo(processesToKill);
                    ActiveProcesses.Clear();

                    handlersToDetach = new EventHandler[processesToKill.Length];
                    for (int i = 0; i < processesToKill.Length; i++)
                    {
                        Process p = processesToKill[i];
                        if (p != null && ExitedHandlers.TryGetValue(p, out EventHandler h))
                            handlersToDetach[i] = h;
                    }

                    ExitedHandlers.Clear();
                }

                if (!SVNLogBridge.IsShuttingDown)
                {
                    try
                    {
                        SVNLogBridge.LogLine(
                            $"[SvnProcessTracker] Shutdown -> killing {processesToKill.Length} SVN processes...");
                    }
                    catch { }
                }

                for (int i = 0; i < processesToKill.Length; i++)
                {
                    Process process = processesToKill[i];
                    if (process == null)
                        continue;

                    EventHandler handler = handlersToDetach[i];
                    if (handler != null)
                    {
                        try { process.Exited -= handler; }
                        catch { }
                    }

                    try
                    {
                        KillTree(process);
                    }
                    catch (Exception ex)
                    {
                        LogErrorSafe($"[SvnProcessTracker] KillAll error: {ex.Message}");
                    }
                    finally
                    {
                        try { process.Dispose(); }
                        catch { }
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _killAllInProgress, 0);
            }
        }

        public static bool HasRunningProcesses()
        {
            lock (LockObject)
            {
                DeadBuffer.Clear();
                bool hasNull = false;

                foreach (Process p in ActiveProcesses)
                {
                    if (p == null)
                    {
                        hasNull = true;
                        continue;
                    }

                    try
                    {
                        if (p.HasExited)
                            DeadBuffer.Add(p);
                    }
                    catch
                    {
                        DeadBuffer.Add(p);
                    }
                }

                if (hasNull)
                    ActiveProcesses.Remove(null);

                for (int i = 0; i < DeadBuffer.Count; i++)
                {
                    Process p = DeadBuffer[i];
                    ActiveProcesses.Remove(p);
                    if (ExitedHandlers.TryGetValue(p, out EventHandler h))
                    {
                        ExitedHandlers.Remove(p);
                        try { p.Exited -= h; }
                        catch { }
                    }
                }

                DeadBuffer.Clear();
                return ActiveProcesses.Count > 0;
            }
        }

        public static int ActiveCount
        {
            get
            {
                lock (LockObject)
                {
                    return ActiveProcesses.Count;
                }
            }
        }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown)
                return;

            try { SVNLogBridge.LogError(message); }
            catch { }
        }
    }
}
