using System;
using UnityEngine;

namespace SVN.Core
{
    // Diagnostyka zawieszen: loguje kazda klatke dluzsza niz 60 ms
    // do pliku sesji (tag FREEZE), razem z liczba aktywnych operacji svn,
    // kolejka dispatchera i licznikami GC.
    //
    // Sam sie tworzy przy starcie, nie trzeba go nigdzie podpinac.
    // Po zlokalizowaniu przyczyny mozna ten plik usunac.
    public sealed class SVNFreezeWatch : MonoBehaviour
    {
        private const float SlowFrameMs = 60f;
        private float _cooldownUntil;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Create()
        {
            var go = new GameObject("[SVNFreezeWatch]");
            DontDestroyOnLoad(go);
            go.AddComponent<SVNFreezeWatch>();
        }

        private void Update()
        {
            float frameMs = Time.unscaledDeltaTime * 1000f;
            if (frameMs < SlowFrameMs) return;
            if (Time.unscaledTime < _cooldownUntil) return;
            _cooldownUntil = Time.unscaledTime + 1f;

            try
            {
                SVNLogger.LogToFile(
                    $"[FREEZE] Frame {frameMs:F1} ms, " +
                    $"svnOps={SvnRunner.ActiveOperationsCount}, " +
                    $"dispatcherPending={UnityMainThreadDispatcher.PendingCount}, " +
                    $"gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)}, " +
                    $"heapMB={GC.GetTotalMemory(false) / (1024 * 1024)}",
                    "FREEZE");
            }
            catch { }
        }
    }
}
