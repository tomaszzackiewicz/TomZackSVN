using System;
using SVN.Core;
using UnityEngine;

public class CleanPanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;
    private bool _isDestroyed;

    private void Awake()
    {
        _isDestroyed = false;
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        svnUI = null;
        svnManager = null;
    }

    public void Button_Clean() => InvokeClean(m => m.LightCleanup(), nameof(SVNClean.LightCleanup));
    public void Button_Vacuum() => InvokeClean(m => m.VacuumCleanup(), nameof(SVNClean.VacuumCleanup));
    public void Button_DeepRepair() => InvokeClean(m => m.DeepRepair(), nameof(SVNClean.DeepRepair));
    public void Button_HardReset() => InvokeClean(m => m.HardReset(), nameof(SVNClean.HardReset));
    public void Button_RepairStructure() => InvokeClean(m => m.RepairStructure(), nameof(SVNClean.RepairStructure));

    private void InvokeClean(Action<SVNClean> action, string operationName)
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNClean module = svnManager.GetModule<SVNClean>();
        if (module == null)
        {
            LogErrorSafe($"[CleanPanel] SVNClean module is not available for '{operationName}'.");
            return;
        }

        try
        {
            action(module);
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
