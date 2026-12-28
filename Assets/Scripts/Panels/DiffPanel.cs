using System;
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
    private bool _isDestroyed;

    public static DiffPanel GetOrFind()
    {
        if (SVNLogBridge.IsShuttingDown)
            return null;

        if (Instance != null)
            return Instance;

        DiffPanel found = FindFirstObjectByType<DiffPanel>(FindObjectsInactive.Include);
        if (found != null && !found._isDestroyed)
            Instance = found;

        return Instance;
    }

    private void Awake()
    {
        _isDestroyed = false;

        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }

        Instance = this;
        EnsureBound();
        SyncSnapshotButtonState();
    }

    private void OnEnable()
    {
        _isDestroyed = false;

        if (SVNLogBridge.IsShuttingDown)
            return;

        if (Instance == null)
            Instance = this;

        EnsureBound();
        SyncSnapshotButtonState();
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (EnsureBound())
        {
            try { svnManager.GetModule<SVNLoad>()?.UpdateUIFromManager(); }
            catch (Exception ex) { LogExceptionSafe(ex); }
        }

        SyncSnapshotButtonState();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;

        if (Instance == this)
            Instance = null;

        svnUI = null;
        svnManager = null;
    }

    public void SetBackToSnapshotsVisible(bool visible)
    {
        if (_isDestroyed || backToSnapshotsButton == null)
            return;

        GameObject btnObj = backToSnapshotsButton.gameObject;
        if (btnObj != null && btnObj.activeSelf != visible)
            btnObj.SetActive(visible);
    }

    public void SyncSnapshotButtonState()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        SVNManager manager = ResolveManager();
        SVNDiff diff = manager?.GetModule<SVNDiff>();
        bool show = diff != null && diff.IsSnapshotDiffContext;
        SetBackToSnapshotsVisible(show);
    }

    public void Button_BrowseDiffFile()
    {
        if (!CanHandleAction())
            return;

        SVNManager manager = ResolveManager();
        try { manager?.GetModule<SVNExternal>()?.BrowseDiffFilePath(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Diff()
    {
        if (!CanHandleAction())
            return;

        SVNManager manager = ResolveManager();
        try { manager?.GetModule<SVNDiff>()?.ExecuteDiff(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_ReturnToSnapshotsFromDiff()
    {
        if (!CanHandleAction())
            return;

        SVNManager manager = ResolveManager();
        try { manager?.GetModule<SVNDiff>()?.ReturnToSnapshotsFromDiff(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    private bool CanHandleAction()
    {
        return !_isDestroyed && isActiveAndEnabled && !SVNLogBridge.IsShuttingDown;
    }

    private bool EnsureBound()
    {
        if (svnUI == null)
            svnUI = SVNUI.Instance;

        return ResolveManager() != null;
    }

    private SVNManager ResolveManager()
    {
        if (svnManager == null)
            svnManager = SVNManager.Instance;

        return svnManager;
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown || ex == null)
            return;

        try { SVNLogBridge.LogException(ex); }
        catch
        {
            try { Debug.LogException(ex); }
            catch { }
        }
    }
}
