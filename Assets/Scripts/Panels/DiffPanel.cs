using SVN.Core;
using UnityEngine;
using UnityEngine.UI;

public class DiffPanel : MonoBehaviour
{
    public static DiffPanel Instance { get; private set; }

    [Header("Snapshots")]
    [SerializeField] private Button backToSnapshotsButton;

    private SVNUI svnUI;
    private SVNManager svnManager;

    public static DiffPanel GetOrFind()
    {
        if (Instance != null)
            return Instance;

        DiffPanel found = FindFirstObjectByType<DiffPanel>(FindObjectsInactive.Include);
        if (found != null)
            Instance = found;

        return Instance;
    }

    private void Awake()
    {
        Instance = this;
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;
        SyncSnapshotButtonState();
    }

    private void OnEnable()
    {
        Instance = this;
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;
        SyncSnapshotButtonState();
    }

    private void Start()
    {
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;

        svnManager?.GetModule<SVNLoad>()?.UpdateUIFromManager();
        SyncSnapshotButtonState();
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    public void SetBackToSnapshotsVisible(bool visible)
    {
        if (backToSnapshotsButton != null)
            backToSnapshotsButton.gameObject.SetActive(visible);
    }

    public void SyncSnapshotButtonState()
    {
        var diff = (svnManager ?? SVNManager.Instance)?.GetModule<SVNDiff>();
        bool show = diff != null && diff.IsSnapshotDiffContext;
        SetBackToSnapshotsVisible(show);
    }

    public void Button_BrowseDiffFile() => (svnManager ?? SVNManager.Instance)?.GetModule<SVNExternal>()?.BrowseDiffFilePath();
    public void Button_Diff() => (svnManager ?? SVNManager.Instance)?.GetModule<SVNDiff>()?.ExecuteDiff();
    public void Button_ReturnToSnapshotsFromDiff() => (svnManager ?? SVNManager.Instance)?.GetModule<SVNDiff>()?.ReturnToSnapshotsFromDiff();
}