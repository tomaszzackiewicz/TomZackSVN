using System;
using SVN.Core;
using UnityEngine;
using UnityEngine.UI;

public class BlamePanel : MonoBehaviour
{
    [SerializeField] private Button openReportButton;
    [SerializeField] private Button backToSnapshotsButton;

    private SVNUI svnUI;
    private SVNManager svnManager;
    private SvnTreeElement _snapshotElement;
    private bool _isDestroyed;

    private void Awake()
    {
        _isDestroyed = false;
    }

    private void OnEnable()
    {
        _isDestroyed = false;
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        _snapshotElement = null;
        svnUI = null;
        svnManager = null;
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();

        try { svnManager?.GetModule<SVNLoad>()?.UpdateUIFromManager(); }
        catch (Exception ex) { LogExceptionSafe(ex); }

        if (backToSnapshotsButton != null && backToSnapshotsButton.gameObject.activeSelf)
            backToSnapshotsButton.gameObject.SetActive(false);
    }

    public void OpenForSnapshotElement(SvnTreeElement element, bool runImmediately = true)
    {
        if (!CanHandleAction())
            return;

        EnsureBound();

        _snapshotElement = element;
        if (!gameObject.activeSelf)
            gameObject.SetActive(true);

        if (backToSnapshotsButton != null)
        {
            bool showBack = element != null;
            if (backToSnapshotsButton.gameObject.activeSelf != showBack)
                backToSnapshotsButton.gameObject.SetActive(showBack);
        }

        if (element == null || svnUI?.BlameTargetFileInput == null)
            return;

        svnUI.BlameTargetFileInput.text = element.FullPath ?? string.Empty;
        if (runImmediately)
            Button_Blame();
    }

    public void Button_BrowseBlameFile()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager?.GetModule<SVNExternal>()?.BrowseBlameFilePath(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Blame()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager?.GetModule<SVNBlame>()?.ExecuteBlame(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_OpenReport()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager?.GetModule<SVNBlame>()?.OpenLastReport(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_BackToSnapshots()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (gameObject.activeSelf)
            gameObject.SetActive(false);

        SvnTreeElement element = _snapshotElement;
        if (element == null)
            return;

        try
        {
            FileSnapshotPanel snapshotPanel = FileSnapshotPanel.GetOrFind();
            if (snapshotPanel != null)
                snapshotPanel.OpenForElement(element, Input.mousePosition);
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
    }

    private bool CanHandleAction()
    {
        return !_isDestroyed && isActiveAndEnabled && !SVNLogBridge.IsShuttingDown;
    }

    private bool EnsureBound()
    {
        if (svnUI == null)
            svnUI = SVNUI.Instance;

        if (svnManager == null)
            svnManager = SVNManager.Instance;

        return svnManager != null;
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
