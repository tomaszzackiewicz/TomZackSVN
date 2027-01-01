using System;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using UnityEngine;

public class CommitPanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;

    private readonly object _refreshLock = new object();
    private CancellationTokenSource _refreshCts;
    private int _refreshVersion;
    private bool _refreshRunning;
    private bool _refreshPending;
    private volatile bool _isEnabled;
    private volatile bool _isDestroyed;

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        _isEnabled = true;

        if (SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        _ = RefreshInBackground();
    }

    private void OnDisable()
    {
        _isEnabled = false;
        CancelPendingRefresh();
    }

    private void OnDestroy()
    {
        _isEnabled = false;
        _isDestroyed = true;
        CancelPendingRefresh();
        svnUI = null;
        svnManager = null;
    }

    private async Task RefreshInBackground()
    {
        lock (_refreshLock)
        {
            if (_refreshRunning)
            {
                // Kolejne OnEnable w trakcie refreshu nie startuje
                // drugiego rownoleglego refreshu. Zapamietujemy tylko,
                // ze po zakonczeniu trzeba odswiezyc jeszcze raz,
                // a wersja uniewaznia render biezacego przebiegu.
                _refreshPending = true;
                _refreshVersion++;
                return;
            }

            _refreshRunning = true;
        }

        try
        {
            int version;
            CancellationToken token;
            CancellationTokenSource ctsToDispose;

            lock (_refreshLock)
            {
                ctsToDispose = _refreshCts;
                _refreshCts = new CancellationTokenSource();
                token = _refreshCts.Token;
                version = ++_refreshVersion;
            }

            DisposeCtsSafe(ctsToDispose);

            SVNStatus statusModule;
            try
            {
                if (!EnsureBound())
                    return;

                statusModule = svnManager.GetModule<SVNStatus>();
            }
            catch (Exception ex)
            {
                LogExceptionSafe(ex);
                return;
            }

            if (statusModule == null)
            {
                LogErrorSafe("[CommitPanel] SVNStatus module not available.");
                return;
            }

            try
            {
                // ExecuteRefreshWithAutoExpand nie przyjmuje tokenu,
                // wiec anulowanie nie zatrzyma samego refreshu w SVNStatus.
                // Token i wersja pilnuja tylko, zeby nieaktualny wynik
                // nie wyrenderowal sie po zamknieciu albo ponownym
                // otwarciu panelu.
                await statusModule.ExecuteRefreshWithAutoExpand().ConfigureAwait(false);

                if (SafeIsCancellationRequested(token) || _isDestroyed || !_isEnabled || SVNLogBridge.IsShuttingDown)
                    return;

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    // Bez sprawdzania tokenu: jego CTS mogl juz zostac
                    // zwolniony przez kolejny refresh, a odczyt
                    // IsCancellationRequested rzucilby wtedy wyjatkiem.
                    // Wersja zalatwia to samo.
                    if (_isDestroyed || !_isEnabled || SVNLogBridge.IsShuttingDown)
                        return;

                    lock (_refreshLock)
                    {
                        if (version != _refreshVersion)
                            return;
                    }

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
                // Cancellation during panel close or shutdown is expected.
            }
            catch (Exception ex)
            {
                if (SafeIsCancellationRequested(token) || _isDestroyed || SVNLogBridge.IsShuttingDown)
                    return;

                LogErrorSafe($"[CommitPanel] Refresh failed: {ex.Message}");
            }
        }
        finally
        {
            bool rerun;

            lock (_refreshLock)
            {
                rerun = _refreshPending
                    && !_isDestroyed
                    && _isEnabled
                    && !SVNLogBridge.IsShuttingDown;
                _refreshPending = false;
                _refreshRunning = false;
            }

            if (rerun)
            {
                try
                {
                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (!_isDestroyed && _isEnabled && !SVNLogBridge.IsShuttingDown)
                            _ = RefreshInBackground();
                    });
                }
                catch
                {
                    // Dispatcher moze juz nie istniec przy zamykaniu aplikacji.
                }
            }
        }
    }

    private static bool SafeIsCancellationRequested(CancellationToken token)
    {
        try
        {
            return token.IsCancellationRequested;
        }
        catch (ObjectDisposedException)
        {
            return true;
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
        CancellationTokenSource ctsToDispose;

        lock (_refreshLock)
        {
            _refreshPending = false;
            _refreshVersion++;
            ctsToDispose = _refreshCts;
            _refreshCts = null;
        }

        DisposeCtsSafe(ctsToDispose);
    }

    private static void DisposeCtsSafe(CancellationTokenSource cts)
    {
        if (cts == null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch { }

        try { cts.Dispose(); }
        catch { }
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
