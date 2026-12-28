using System;
using SVN.Core;
using UnityEngine;

[DisallowMultipleComponent]
public class SettingsPanel : MonoBehaviour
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

        SVNSettings module = GetSettingsModule(logIfMissing: false);
        if (module != null)
            InvokeAction(module, m => m.UpdateUIFromManager(), nameof(SVNSettings.UpdateUIFromManager));
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        svnUI = null;
        svnManager = null;
    }

    private bool EnsureBound()
    {
        if (svnUI == null)
            svnUI = SVNUI.Instance;

        if (svnManager == null)
            svnManager = SVNManager.Instance;

        return svnManager != null;
    }

    private bool CanHandleAction()
    {
        return !_isDestroyed && isActiveAndEnabled && !SVNLogBridge.IsShuttingDown;
    }

    private SVNSettings GetSettingsModule(bool logIfMissing = true)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return null;

        EnsureBound();

        SVNSettings module = svnManager?.GetModule<SVNSettings>();
        if (module == null && logIfMissing)
            LogErrorSafe("[SettingsPanel] SVNSettings module is not available.");

        return module;
    }

    public void Button_SaveWorkingDir() => InvokeModule(m => m.SaveWorkingDir(), nameof(SVNSettings.SaveWorkingDir));
    public void Button_SaveRepoUrl() => InvokeModule(m => m.SaveRepoUrl(), nameof(SVNSettings.SaveRepoUrl));
    public void Button_SaveSSHKeyPath() => InvokeModule(m => m.SaveSSHKeyPath(), nameof(SVNSettings.SaveSSHKeyPath));
    public void Button_SaveMergeEditorPath() => InvokeModule(m => m.SaveMergeEditorPath(), nameof(SVNSettings.SaveMergeEditorPath));
    public void Button_SaveDiffToolPath() => InvokeModule(m => m.SaveDiffToolPath(), nameof(SVNSettings.SaveDiffToolPath));
    public void Button_SaveResolveToolPath() => InvokeModule(m => m.SaveResolveToolPath(), nameof(SVNSettings.SaveResolveToolPath));
    public void Button_SaveBlameToolPath() => InvokeModule(m => m.SaveBlameToolPath(), nameof(SVNSettings.SaveBlameToolPath));

    // === Path Settings ===
    public void Button_SavePaths() => InvokeModule(m => m.SavePaths(), nameof(SVNSettings.SavePaths));
    public void Button_DetectPaths() => InvokeModule(m => m.DetectPaths(), nameof(SVNSettings.DetectPaths));
    public void Button_ValidateAncestry() => InvokeModule(m => m.ValidateAncestry(), nameof(SVNSettings.ValidateAncestry));

    private void InvokeModule(Action<SVNSettings> action, string operationName)
    {
        if (!CanHandleAction() || action == null)
            return;

        SVNSettings module = GetSettingsModule(logIfMissing: true);
        if (module == null)
            return;

        InvokeAction(module, action, operationName);
    }

    private static void InvokeAction(SVNSettings module, Action<SVNSettings> action, string operationName)
    {
        try
        {
            action(module);
        }
        catch (Exception ex)
        {
            LogErrorSafe($"[SettingsPanel] {operationName} failed: {ex.Message}");
            LogExceptionSafe(ex);
        }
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
