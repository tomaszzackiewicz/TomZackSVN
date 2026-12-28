using System;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using UnityEngine;

public class CommitPanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;
    private CancellationTokenSource _refreshCts;
    private int _refreshVersion;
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
        _ = RefreshInBackground();
    }

    private void OnDisable()
    {
        CancelPendingRefresh();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        CancelPendingRefresh();
        svnUI = null;
        svnManager = null;
    }

    private async Task RefreshInBackground()
    {
        int version;
        CancellationToken token;

        lock (this)
        {
            CancelPendingRefreshLocked();
            _refreshCts = new CancellationTokenSource();
            token = _refreshCts.Token;
            version = ++_refreshVersion;
        }

        if (!EnsureBound())
            return;

        SVNStatus statusModule = svnManager.GetModule<SVNStatus>();
        if (statusModule == null)
        {
            LogErrorSafe("[CommitPanel] SVNStatus module not available.");
            return;
        }

        try
        {
            await statusModule.ExecuteRefreshWithAutoExpand().ConfigureAwait(false);

            if (token.IsCancellationRequested || _isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (token.IsCancellationRequested || _isDestroyed || SVNLogBridge.IsShuttingDown)
                    return;

                if (version != _refreshVersion || !isActiveAndEnabled)
                    return;

                try
                {
                    statusModule.RenderCommitTreeIfNeeded();
                    statusModule.UpdateSelectedSizeDisplay();
                }
                catch (Exception ex)
                {
                    LogErrorSafe($"[CommitPanel] UI update failed: {ex.Message}");
                }
            });
        }
        catch (OperationCanceledException)
        {
            // Anulowanie przy zamknięciu panelu lub shutdownie jest oczekiwane.
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || _isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            LogErrorSafe($"[CommitPanel] Refresh failed: {ex.Message}");
        }
    }

    public void Button_ShowModified()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNStatus>()?.ShowOnlyModified(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_Commit()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCommit>()?.CommitAll(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_CommitSelected()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNCommit>()?.CommitSelected(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_CancelCommit()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        CancelPendingRefresh();

        if (!EnsureBound())
            return;

        try { svnManager.GetModule<SVNCommit>()?.CancelOperation(); }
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

    private void CancelPendingRefresh()
    {
        lock (this)
        {
            CancelPendingRefreshLocked();
        }
    }

    private void CancelPendingRefreshLocked()
    {
        _refreshVersion++;

        if (_refreshCts == null)
            return;

        try { _refreshCts.Cancel(); }
        catch { }

        try { _refreshCts.Dispose(); }
        catch { }

        _refreshCts = null;
    }

    private static void LogErrorSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogErrorToOutput(message); }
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
