using System;
using System.Threading.Tasks;
using SVN.Core;
using UnityEngine;

public class BranchPanel : MonoBehaviour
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

        EnsureBound();

        try { SvnPathSettingsOperations.RefreshPathStatus(svnUI); }
        catch (Exception ex) { LogExceptionSafe(ex); }

        if (svnUI != null && svnUI.BranchTagConsoleText != null)
        {
            try { SVNLogBridge.UpdateUIField(svnUI.BranchTagConsoleText, string.Empty, "BRANCH_TAG", append: false); }
            catch { }
        }

        SVNBranchTag branchTag = GetModule(logIfMissing: false);
        if (branchTag != null)
            RunAsync(branchTag.RefreshIfEmpty(), "RefreshIfEmpty");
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

    private SVNBranchTag GetModule(bool logIfMissing = true)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return null;

        EnsureBound();

        SVNBranchTag module = svnManager?.GetModule<SVNBranchTag>();
        if (module == null && logIfMissing)
            LogErrorSafe("[BranchPanel] SVNBranchTag module is not available.");

        return module;
    }

    public void Button_CreateBranchFromTrunk()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.CreateBranchFromTrunk(), nameof(m.CreateBranchFromTrunk));
    }

    public void Button_CreateBranchFromSelected()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.CreateBranchFromSelected(), nameof(m.CreateBranchFromSelected));
    }

    public void Button_ShowDetails()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.ShowDetailsForSelected(), nameof(m.ShowDetailsForSelected));
    }

    public void Button_SwitchBranch()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.SwitchToSelectedBranch(), nameof(m.SwitchToSelectedBranch));
    }

    public void Button_SwitchTag()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.SwitchToSelectedTag(), nameof(m.SwitchToSelectedTag));
    }

    public void Button_DiffWithCurrentBranch()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.DiffWithCurrent(false), "DiffWithCurrent(branch)");
    }

    public void Button_DiffWithCurrentTag()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.DiffWithCurrent(true), "DiffWithCurrent(tag)");
    }

    public void Button_DeleteBranch()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.DeleteSelectedBranch(), nameof(m.DeleteSelectedBranch));
    }

    public void Button_DeleteTag()
    {
        if (!CanHandleAction()) return;
        SVNBranchTag m = GetModule();
        if (m != null) RunAsync(m.DeleteSelectedTag(), nameof(m.DeleteSelectedTag));
    }

    public void Button_ValidateAncestry()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager?.GetModule<SVNSettings>()?.ValidateAncestry(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_OpenPathSettings()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager?.PanelHandler?.Button_OpenSettings(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    private void RunAsync(Task task, string operationName)
    {
        if (task == null)
            return;

        _ = ObserveTaskAsync(task, operationName);
    }

    private async Task ObserveTaskAsync(Task task, string operationName)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Anulowanie operacji jest oczekiwane.
        }
        catch (Exception ex)
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            LogErrorSafe($"[BranchPanel] {operationName} failed: {ex.Message}");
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
