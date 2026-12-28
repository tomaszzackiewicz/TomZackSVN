using System;
using SVN.Core;
using UnityEngine;

public class CheckoutPanel : MonoBehaviour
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

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
    }

    public void Button_BrowseDestFolder()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNExternal>()?.BrowseDestinationFolderPathCheckout(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_BrowsePrivateKey()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNExternal>()?.BrowsePrivateKeyPathCheckout(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_UpdateProjectInfo()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCheckout>()?.UpdateProjectInfo(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Export()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCheckout>()?.ExportRepository(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Checkout()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCheckout>()?.StartCheckout(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Pause()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCheckout>()?.PauseCheckout(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Cancel()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try
        {
            SVNRepoRepair repair = svnManager.GetModule<SVNRepoRepair>();
            SVNCheckout checkout = svnManager.GetModule<SVNCheckout>();

            if (repair != null && repair.IsProcessing)
            {
                repair.CancelRepair();
                return;
            }

            checkout?.CancelCheckout();
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
    }

    public void Button_Resume()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCheckout>()?.ResumeCheckout(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_RepairWorkingCopy()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNRepoRepair>()?.ForceRepairWorkingCopy(); }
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
