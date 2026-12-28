using System;
using SVN.Core;
using UnityEngine;

public class IgnoredPanel : MonoBehaviour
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

        if (SVNLogBridge.IsShuttingDown)
            return;

        if (!EnsureBound())
            return;

        InvokeIgnore(m => m.RefreshIgnoredPanel(), nameof(SVNIgnore.RefreshIgnoredPanel));
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        svnUI = null;
        svnManager = null;
    }

    public void Button_RefreshRules() => InvokeIgnore(m => m.RefreshIgnoredPanel(), nameof(SVNIgnore.RefreshIgnoredPanel));
    public void Button_ReloadIgnoreRules() => InvokeIgnore(m => m.ReloadIgnoreRules(), nameof(SVNIgnore.ReloadIgnoreRules));
    public void Button_PushLocalRulesToSvn() => InvokeIgnore(m => m.PushLocalRulesToSvn(), nameof(SVNIgnore.PushLocalRulesToSvn));
    public void Button_OpenIgnoredFilesInEditor() => InvokeIgnore(m => m.OpenIgnoredFilesInEditor(), nameof(SVNIgnore.OpenIgnoredFilesInEditor));
    public void Button_OpenIgnoreConfigInEditor() => InvokeIgnore(m => m.OpenIgnoreConfigInEditor(), nameof(SVNIgnore.OpenIgnoreConfigInEditor));
    public void Button_DeleteSvnGlobalIgnoreProperty() => InvokeIgnore(m => m.DeleteSvnGlobalIgnoreProperty(), nameof(SVNIgnore.DeleteSvnGlobalIgnoreProperty));

    private void InvokeIgnore(Action<SVNIgnore> action, string operationName)
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNIgnore module = svnManager.GetModule<SVNIgnore>();
        if (module == null)
        {
            LogErrorSafe($"[IgnoredPanel] SVNIgnore module is not available for '{operationName}'.");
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
