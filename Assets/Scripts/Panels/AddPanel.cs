using System;
using SVN.Core;
using UnityEngine;

[DisallowMultipleComponent]
public class AddPanel : MonoBehaviour
{
    private SVNUI _svnUI;
    private SVNManager _svnManager;
    private SVNLoad _svnLoad;
    private SVNExternal _svnExternal;

    private bool _isDestroyed;
    private bool _loggedMissingManager;

    private void Awake()
    {
        _isDestroyed = false;
    }

    private void OnEnable()
    {
        _isDestroyed = false;

        if (EnsureBound())
        {
            try { _svnLoad?.UpdateUIFromManager(); }
            catch (Exception ex) { LogExceptionSafe(ex); }
        }
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        _svnUI = null;
        _svnManager = null;
        _svnLoad = null;
        _svnExternal = null;
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!EnsureBound())
        {
            if (!_loggedMissingManager)
            {
                _loggedMissingManager = true;
                LogErrorSafe("[AddPanel] SVNManager.Instance is null on Start; will retry on interaction.");
            }
            return;
        }

        try { _svnLoad?.UpdateUIFromManager(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_BrowseDestFolder()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { _svnExternal?.BrowseDestinationFolderPathLoad(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_BrowsePrivateKey()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { _svnExternal?.BrowsePrivateKeyPathLoad(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_LoadRepo()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { _svnLoad?.LoadRepoPathAndRefresh(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    private bool CanHandleAction()
    {
        return !_isDestroyed && isActiveAndEnabled && !SVNLogBridge.IsShuttingDown;
    }

    private bool EnsureBound()
    {
        if (_svnUI == null)
            _svnUI = SVNUI.Instance;

        if (_svnManager == null)
            _svnManager = SVNManager.Instance;

        if (_svnManager == null)
            return false;

        if (_svnLoad == null)
            _svnLoad = _svnManager.GetModule<SVNLoad>();

        if (_svnExternal == null)
            _svnExternal = _svnManager.GetModule<SVNExternal>();

        return true;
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
