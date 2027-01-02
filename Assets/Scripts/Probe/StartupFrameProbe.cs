using System.Collections;
using System.Diagnostics;
using UnityEngine;
using SVN.Core;

[DefaultExecutionOrder(-10000)]
public class StartupFrameProbe : MonoBehaviour
{
    private static readonly Stopwatch _sw = Stopwatch.StartNew();
    private const int FramesToLog = 15;

    private static void Log(string stage)
    {
        string msg = $"[STARTUP] {stage} at {_sw.ElapsedMilliseconds} ms, " +
                     $"realtime={Time.realtimeSinceStartup:F3}s, frame={Time.frameCount}";
        UnityEngine.Debug.Log(msg);
        try { SVNLogBridge.LogToFile(msg, "STARTUP"); } catch { }
    }

    private void Awake() => Log("Awake (first script)");
    private void OnEnable() => Log("OnEnable");

    private void Start()
    {
        Log("Start (before other Starts)");
        StartCoroutine(EndOfFrameProbe());
    }

    private void Update()
    {
        if (Time.frameCount <= FramesToLog)
            Log($"Update, delta={Time.deltaTime * 1000f:F1} ms");
    }

    private void LateUpdate()
    {
        if (Time.frameCount <= FramesToLog)
            Log("LateUpdate (first script)");
    }

    private IEnumerator EndOfFrameProbe()
    {
        while (Time.frameCount <= FramesToLog)
        {
            yield return new WaitForEndOfFrame();
            Log("EndOfFrame (after render)");
        }
        enabled = false;
    }
}