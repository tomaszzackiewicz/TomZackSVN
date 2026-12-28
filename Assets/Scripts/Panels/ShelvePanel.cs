using System;
using SVN.Core;
using UnityEngine;

[DisallowMultipleComponent]
public class ShalvePanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;
    private bool _isDestroyed;

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void OnEnable()
    {
        _isDestroyed = false;

        if (SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        svnUI = null;
        svnManager = null;
    }

    public void Button_Stash() => InvokeModule(m => m.ExecuteShelve(), nameof(SVNShelve.ExecuteShelve));
    public void Button_Refresh() => InvokeModule(m => m.RefreshShelvesUI(), nameof(SVNShelve.RefreshShelvesUI));

    private void InvokeModule(Action<SVNShelve> action, string operationName)
    {
        if (!CanHandleAction() || action == null || !EnsureBound())
            return;

        SVNShelve module = svnManager.GetModule<SVNShelve>();
        if (module == null)
        {
            LogErrorSafe($"[ShalvePanel] SVNShelve module is not available for '{operationName}'.");
            return;
        }

        try
        {
            action(module);
        }
        catch (Exception ex)
        {
            LogErrorSafe($"[ShalvePanel] {operationName} failed: {ex.Message}");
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

    private static void LogErrorSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogError(message); }
        catch
        {
            try { Debug.LogError(message); }
            catch { }
        }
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
