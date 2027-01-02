using System.Diagnostics;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using SVN.Core;

[DefaultExecutionOrder(10000)]
public class StartupFrameProbeLate : MonoBehaviour
{
    private static readonly Stopwatch _sw = Stopwatch.StartNew();

    private static void Log(string stage)
    {
        string msg = $"[STARTUP-LATE] {stage} at {_sw.ElapsedMilliseconds} ms, " +
                     $"realtime={Time.realtimeSinceStartup:F3}s, frame={Time.frameCount}";
        UnityEngine.Debug.Log(msg);
        try { SVNLogBridge.LogToFile(msg, "STARTUP"); } catch { }
    }

    private void Awake() => Log("Awake (last script)");
    private void OnEnable() => Log("OnEnable (last script)");

    private void Start()
    {
        Log("Start (last script)");
        Census();
    }

    private static void Census()
    {
        var roots = SceneManager.GetActiveScene().GetRootGameObjects();

        int transforms = 0, transformsActive = 0;
        foreach (var root in roots)
        {
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                transforms++;
                if (t.gameObject.activeInHierarchy) transformsActive++;
            }
        }

        Log($"Census GameObjects: {transformsActive} active / {transforms} total");
        CensusType<TextMeshProUGUI>(roots, "TextMeshProUGUI");
        CensusType<TMP_InputField>(roots, "TMP_InputField");
        CensusType<TMP_Dropdown>(roots, "TMP_Dropdown");
        CensusType<Button>(roots, "Button");
        CensusType<ScrollRect>(roots, "ScrollRect");
        CensusType<LayoutGroup>(roots, "LayoutGroup");
        CensusType<ContentSizeFitter>(roots, "ContentSizeFitter");
        CensusType<MonoBehaviour>(roots, "MonoBehaviour");
    }

    private static void CensusType<T>(GameObject[] roots, string label)
    where T : Component
    {
        int total = 0, active = 0, missing = 0;
        foreach (var root in roots)
        {
            foreach (var c in root.GetComponentsInChildren<T>(true))
            {
                if (c == null)
                {
                    missing++;
                    continue;
                }
                total++;
                if (c.gameObject.activeInHierarchy) active++;
            }
        }
        Log($"Census {label}: {active} active / {total} total" +
            (missing > 0 ? $", missing scripts: {missing}" : string.Empty));
    }
}