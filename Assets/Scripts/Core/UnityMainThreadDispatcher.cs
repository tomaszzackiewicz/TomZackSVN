using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UnityEngine;

namespace SVN.Core
{
    public class UnityMainThreadDispatcher : MonoBehaviour
    {
        // LinkedList pozwala na AddFirst w O(1) bez realokacji całej kolejki
        // przy odkładaniu niewykonanych akcji z bieżącego budżetu klatki.
        private static readonly LinkedList<Action> ExecutionQueue = new LinkedList<Action>();
        private static readonly List<Action> BatchBuffer = new List<Action>(512);
        // 2 ms, nie 8 ms. Budzet jest sprawdzany MIEDZY akcjami, wiec jedna
        // ciezka akcja (przebudowa TMP) i tak go przekracza. Przy 8 ms
        // dispatcher dokladal pol klatki pracy do kazdej klatki po kliknieciu.
        private static readonly long MaxProcessingTicks = (long)(Stopwatch.Frequency * 0.002); // 2 ms

        private static UnityMainThreadDispatcher _instance;
        private static int _mainThreadId = -1;
        private static volatile bool _isQuitting;

        private const int MaxBatchSize = 512;
        private const int BacklogThreshold = 100;
        private static bool _backlogReported;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Bootstrap()
        {
            _isQuitting = false;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            Application.wantsToQuit -= OnWantsToQuit;
            Application.wantsToQuit += OnWantsToQuit;
            Application.quitting -= OnApplicationQuitting;
            Application.quitting += OnApplicationQuitting;
            CreateInstance();
        }

        // wantsToQuit leci PRZED OnApplicationQuit i przed OnDestroy.
        // Samo ustawienie flagi w OnApplicationQuit nie konczylo aplikacji,
        // bo niszczenie obiektow i procesy svn/ssh dalej trzymaly proces.
        // Tu zabijamy procesy potomne i w buildzie konczymy proces od razu.
        private static bool OnWantsToQuit()
        {
            _isQuitting = true;
            ClearQueuesLocked();
            SVNForceShutdown.ShutdownNow();
            return true;
        }

        /// <summary>
        /// Czy bieżący wątek to main thread Unity. Przed Bootstrap (np. poza play mode)
        /// zwraca bezpieczne true.
        /// </summary>
        public static bool IsMainThread =>
            _mainThreadId == -1 ||
            Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        public static void Enqueue(Action action)
        {
            if (action == null || _isQuitting || SVNLogBridge.IsShuttingDown)
                return;

            lock (ExecutionQueue)
            {
                if (_isQuitting || SVNLogBridge.IsShuttingDown)
                    return;

                ExecutionQueue.AddLast(action);
            }
        }

        public static int PendingCount
        {
            get { lock (ExecutionQueue) { return ExecutionQueue.Count; } }
        }

        private void Update()
        {
            if (_instance != this)
                return;

            if (_isQuitting || SVNLogBridge.IsShuttingDown)
            {
                ClearQueuesLocked();
                return;
            }

            int pendingTotal;
            int countToTake;

            lock (ExecutionQueue)
            {
                int currentCount = ExecutionQueue.Count;
                if (currentCount == 0)
                {
                    if (_backlogReported)
                    {
                        _backlogReported = false;
                        LogToFileSafe("[Dispatcher] Queue backlog resolved.", "WARN");
                    }
                    return;
                }

                countToTake = currentCount < MaxBatchSize ? currentCount : MaxBatchSize;
                BatchBuffer.Clear();

                for (int i = 0; i < countToTake; i++)
                {
                    LinkedListNode<Action> node = ExecutionQueue.First;
                    if (node == null)
                        break;

                    BatchBuffer.Add(node.Value);
                    ExecutionQueue.RemoveFirst();
                }

                pendingTotal = BatchBuffer.Count + ExecutionQueue.Count;
            }

            if (pendingTotal > BacklogThreshold && !_backlogReported)
            {
                _backlogReported = true;
                LogToFileSafe(
                    $"[Dispatcher] Queue backlog: {pendingTotal} pending actions — UI updates lagging (slow actions or throttled main loop).",
                    "WARN");
            }

            long startTicks = Stopwatch.GetTimestamp();
            int executed = 0;
            int batchCount = BatchBuffer.Count;

            for (int i = 0; i < batchCount; i++)
            {
                if (_isQuitting || SVNLogBridge.IsShuttingDown)
                {
                    ClearQueuesLocked();
                    return;
                }

                if (executed > 0 && (Stopwatch.GetTimestamp() - startTicks) >= MaxProcessingTicks)
                {
                    lock (ExecutionQueue)
                    {
                        for (int j = batchCount - 1; j >= i; j--)
                        {
                            Action deferred = BatchBuffer[j];
                            if (deferred != null)
                                ExecutionQueue.AddFirst(deferred);
                        }
                    }
                    break;
                }

                Action action = BatchBuffer[i];
                executed++;

                if (action == null)
                    continue;

                long actionStart = Stopwatch.GetTimestamp();
                try
                {
                    action.Invoke();
                }
                catch (Exception ex)
                {
                    if (!_isQuitting && !SVNLogBridge.IsShuttingDown)
                    {
                        try { UnityEngine.Debug.LogError($"[UnityMainThreadDispatcher] Action failed: {ex}"); }
                        catch { }
                    }
                }
                finally
                {
                    double actionMs = (Stopwatch.GetTimestamp() - actionStart) * 1000.0 / Stopwatch.Frequency;
                    if (actionMs > 16.0)
                    {
                        var method = action.Method;
                        LogToFileSafe(
                            $"[FREEZE] Dispatcher action {actionMs:F1} ms: " +
                            $"{method.DeclaringType?.FullName}.{method.Name}, pending={PendingCount}",
                            "FREEZE");
                    }
                }
            }

            lock (ExecutionQueue)
            {
                BatchBuffer.Clear();
            }
        }

        public static void EnsureExists()
        {
            if (_instance != null)
                return;

#if UNITY_EDITOR
            if (!Application.isPlaying)
                return;
#endif

            if (_isQuitting || SVNLogBridge.IsShuttingDown)
                return;

            if (Application.isPlaying && _instance == null)
            {
                SynchronizationContext ctx = SynchronizationContext.Current;
                if (ctx != null && ctx.GetType().Name.Contains("Unity"))
                    CreateInstance();
            }
        }

        private static void CreateInstance()
        {
            if (_instance != null || _isQuitting || SVNLogBridge.IsShuttingDown)
                return;

            var go = new GameObject("SVN_MainThreadDispatcher");
            _instance = go.AddComponent<UnityMainThreadDispatcher>();
            DontDestroyOnLoad(go);
        }

        // Nie niszczymy hosta — dispatcher może siedzieć na współdzielonym obiekcie UI.
        // Redundantna kopia jest neutralizowana przez wyłączenie komponentu.
        private void Awake()
        {
            if (_mainThreadId == -1)
                _mainThreadId = Thread.CurrentThread.ManagedThreadId;

            if (_instance != null && _instance != this)
            {
                enabled = false;
                return;
            }

            _instance = this;
            _isQuitting = false;
        }

        private void OnApplicationQuit()
        {
            _isQuitting = true;
            ClearQueuesLocked();
        }

        private void OnDestroy()
        {
            if (_instance == this)
            {
                _instance = null;
                _isQuitting = true;
                ClearQueuesLocked();
            }
        }

        private static void OnApplicationQuitting()
        {
            _isQuitting = true;
            ClearQueuesLocked();
            SVNForceShutdown.ShutdownNow();
        }

        private static void ClearQueuesLocked()
        {
            lock (ExecutionQueue)
            {
                _backlogReported = false;
                ExecutionQueue.Clear();
                BatchBuffer.Clear();
            }
        }

        private static void LogToFileSafe(string message, string level)
        {
            if (_isQuitting || SVNLogBridge.IsShuttingDown)
                return;

            try { SVNLogBridge.LogToFile(message, level); }
            catch { }
        }
    }
}
