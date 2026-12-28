using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SFB;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Panel LOCKÓW — routing przycisków.
///
/// === KONWENCJA NAZW (od ŹRÓDŁA scope, nie od etykiety przycisku):
///  ...FromInput     → czyta POLE TEKSTOWE (lockScopeInput / '.' / Browse)
///  ...FromSelection → czyta ZAZNACZENIE w drzewie (checkbox: folder→poddrzewo,
///                     plik→plik; brak = odmowa z instrukcją)
///
/// Wrappery o starych nazwach pozostają jako aliasy — On Click dalej działa.
///
/// === NATYCHMIASTOWY REFRESH TABELI PROTECTED:
/// Każda akcja zmieniająca stan (Protect/Unprotect/Lock/Unlock — Selected,
/// All, In-Path) jest AWAITOWANA, a PO zakończeniu woła NotifyProtectedTable()
/// → tabela w ProtectedPanel dociąga świeży snapshot od razu.
/// Wyjątek: UnprotectAllButton (async void w module) → notify teraz + po 2 s.
/// </summary>
public class LocksPanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;

    [Header("AutoLock — przeciągnij tu przycisk AutoLock, aby widzieć stan ON/OFF")]
    [SerializeField] private Button autoLockButton = null;

    [Header("Scope (wspólny dla Lock/Protect in path — wymagane; '.' = całe WC)")]
    [SerializeField] private TMP_InputField lockScopeInput = null;
    [SerializeField] private Button lockScopeBrowseButton = null;

    [Header("Tabela Protected — refresh po akcjach (opcjonalne; puste = auto-find)")]
    [SerializeField] private ProtectedPanel protectedTablePanel = null;

    private bool _isDestroyed;
    private bool _projectChangedSubscribed;
    private int _sessionVersion;
    private CancellationTokenSource _delayedNotifyCts;

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        Interlocked.Increment(ref _sessionVersion);

        if (SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        SubscribeProjectChanged();
        UpdateAutoLockLabel();
    }

    private void OnDisable()
    {
        Interlocked.Increment(ref _sessionVersion);
        CancelDelayedNotify();
        UnsubscribeProjectChanged();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        CancelDelayedNotify();
        UnsubscribeProjectChanged();
        svnUI = null;
        svnManager = null;
        protectedTablePanel = null;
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

    private void SubscribeProjectChanged()
    {
        if (_projectChangedSubscribed || svnManager == null)
            return;

        svnManager.OnProjectChanged += OnProjectChangedForLabel;
        _projectChangedSubscribed = true;
    }

    private void UnsubscribeProjectChanged()
    {
        if (!_projectChangedSubscribed)
            return;

        if (svnManager != null)
        {
            try { svnManager.OnProjectChanged -= OnProjectChangedForLabel; }
            catch { }
        }

        _projectChangedSubscribed = false;
    }

    private void LogToLockPanel(string message, bool append = true)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int version = _sessionVersion;
        string safeMessage = message ?? string.Empty;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown || version != _sessionVersion)
                return;

            SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
            if (ui?.LockDisplayArea != null)
                SVNLogBridge.UpdateUIField(ui.LockDisplayArea, safeMessage, append: append);
            else
                SVNLogBridge.LogLine(safeMessage, append);
        });
    }

    private void OnProjectChangedForLabel(SVNProject project)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int version = _sessionVersion;
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown || version != _sessionVersion)
                return;

            UpdateAutoLockLabel();
        });
    }

    private void UpdateAutoLockLabel()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || autoLockButton == null)
            return;

        if (!EnsureBound())
            return;

        SVNAutoLock autoLock = svnManager.GetModule<SVNAutoLock>();
        if (autoLock == null)
            return;

        string text = autoLock.Enabled ? "AutoLock: ON" : "AutoLock: OFF";

        TMP_Text label = autoLockButton.GetComponentInChildren<TMP_Text>();
        if (label != null)
        {
            label.text = text;
            return;
        }

        Text legacyLabel = autoLockButton.GetComponentInChildren<Text>();
        if (legacyLabel != null)
            legacyLabel.text = text;
    }

    // ===================================================================
    //  TABELA PROTECTED — NATYCHMIASTOWY REFRESH PO AKCJACH
    // ===================================================================

    private void NotifyProtectedTable()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int version = _sessionVersion;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown || version != _sessionVersion)
                return;

            ProtectedPanel panel = protectedTablePanel;

            if (panel == null)
            {
                panel = FindFirstObjectByType<ProtectedPanel>(FindObjectsInactive.Include);
                if (panel != null)
                    protectedTablePanel = panel;
            }

            try { panel?.NotifyProtectionChanged(); }
            catch (Exception ex) { LogExceptionSafe(ex); }
        });
    }

    private void ScheduleDelayedProtectedNotify(TimeSpan delay)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        CancelDelayedNotify();
        CancellationTokenSource cts = new CancellationTokenSource();
        _delayedNotifyCts = cts;
        int version = _sessionVersion;

        _ = NotifyProtectedTableDelayedAsync(delay, version, cts.Token);
    }

    private async Task NotifyProtectedTableDelayedAsync(TimeSpan delay, int version, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (token.IsCancellationRequested || _isDestroyed || SVNLogBridge.IsShuttingDown || version != _sessionVersion)
            return;

        NotifyProtectedTable();
    }

    private void CancelDelayedNotify()
    {
        if (_delayedNotifyCts == null)
            return;

        try { _delayedNotifyCts.Cancel(); }
        catch { }

        try { _delayedNotifyCts.Dispose(); }
        catch { }

        _delayedNotifyCts = null;
    }

    // ================= PRZYCISKI — LOCKI =================

    public async void Button_Lock()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNLock lockModule = svnManager.GetModule<SVNLock>();
        if (lockModule == null)
        {
            Debug.LogWarning("[LocksPanel] SVNLock module is not registered.");
            return;
        }

        try
        {
            await lockModule.LockModified().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Lock] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    public async void Button_Unlock()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNLock lockModule = svnManager.GetModule<SVNLock>();
        if (lockModule == null)
        {
            Debug.LogWarning("[LocksPanel] SVNLock module is not registered.");
            return;
        }

        try
        {
            await lockModule.UnlockAll().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Unlock] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    public void Button_ShowLocks()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNLock>()?.ShowAllLocksButton(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public async void Button_CleanupLocks()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNLock lockModule = svnManager.GetModule<SVNLock>();
        if (lockModule == null)
        {
            Debug.LogWarning("[LocksPanel] SVNLock module is not registered.");
            return;
        }

        try
        {
            await lockModule.CleanupLocks().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Cleanup] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    // ================= PRZYCISKI — PROTECTED =================

    public void Button_ShowProtected()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        try { svnManager.GetModule<SVNFileProtection>()?.ShowProtectedButton(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public async void Button_Protect()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNFileProtection protection = svnManager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            Debug.LogWarning("[LocksPanel] SVNFileProtection module is not registered in SVNManager.");
            return;
        }

        List<string> selected = GetSelectedFiles();

        try
        {
            await protection.ProtectFiles(selected).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Protect] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    public async void Button_Unprotect()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNFileProtection protection = svnManager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            Debug.LogWarning("[LocksPanel] SVNFileProtection module is not registered in SVNManager.");
            return;
        }

        List<string> selected = GetSelectedFiles();

        try
        {
            await protection.UnprotectFiles(selected).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Unprotect] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    public void Button_UnprotectAll()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNFileProtection protection = svnManager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            Debug.LogWarning("[LocksPanel] SVNFileProtection module is not registered in SVNManager.");
            return;
        }

        try { protection.UnprotectAllButton(); }
        catch (Exception ex) { LogExceptionSafe(ex); }

        NotifyProtectedTable();
        ScheduleDelayedProtectedNotify(TimeSpan.FromSeconds(2));
    }

    // ===================================================================
    //  LOCK PROTECTED — scope z INPUTA (pole tekstowe / Browse / '.')
    // ===================================================================

    public async void Button_LockProtectedFromInput()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNLock lockModule = svnManager.GetModule<SVNLock>();
        if (lockModule == null)
        {
            Debug.LogWarning("[LocksPanel] SVNLock module is not registered.");
            return;
        }

        string scope = lockScopeInput != null ? lockScopeInput.text : string.Empty;

        try
        {
            await lockModule.LockAllProtectedAsync(scope).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Lock] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    // ===================================================================
    //  LOCK PROTECTED — scope z ZAZNACZENIA w drzewie
    // ===================================================================

    public async void Button_LockProtectedFromSelection()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNLock lockModule = svnManager.GetModule<SVNLock>();
        if (lockModule == null)
        {
            Debug.LogWarning("[LocksPanel] SVNLock module is not registered.");
            return;
        }

        string scope = ResolveScopeFromSelection();
        if (string.IsNullOrWhiteSpace(scope))
        {
            LogToLockPanel(
                $"<color={SVNColors.Warning}>[Lock] Nothing selected — select a folder (or file) in the tree first, " +
                "or type a path / '.' in the scope field.</color>");
            return;
        }

        try
        {
            await lockModule.LockAllProtectedAsync(scope).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Lock] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    // ===================================================================
    //  PROTECT FILES IN PATH — scope z INPUTA
    // ===================================================================

    public async void Button_ProtectFilesFromInput()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNFileProtection protection = svnManager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            Debug.LogWarning("[LocksPanel] SVNFileProtection module is not registered in SVNManager.");
            return;
        }

        string scope = lockScopeInput != null ? lockScopeInput.text : string.Empty;

        try
        {
            await protection.ProtectInPathAsync(scope).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Protect] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    // ===================================================================
    //  PROTECT FILES IN PATH — scope z ZAZNACZENIA w drzewie
    // ===================================================================

    public async void Button_ProtectFilesFromSelection()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNFileProtection protection = svnManager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            Debug.LogWarning("[LocksPanel] SVNFileProtection module is not registered in SVNManager.");
            return;
        }

        string scope = ResolveScopeFromSelection();
        if (string.IsNullOrWhiteSpace(scope))
        {
            LogToLockPanel(
                $"<color={SVNColors.Warning}>[Protect] Nothing selected — select a folder (or file) in the tree first, " +
                "or type a path / '.' in the scope field.</color>");
            return;
        }

        try
        {
            await protection.ProtectInPathAsync(scope).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            LogToLockPanel($"<color={SVNColors.Warning}>[Protect] Error:</color> {ex.Message}");
        }

        NotifyProtectedTable();
    }

    // ===================================================================
    //  BROWSE (wspólny dla obu „…in Path" — wpisuje do pola scope)
    // ===================================================================

    public void Button_BrowseLockScope()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        string root = string.IsNullOrEmpty(svnManager?.WorkingDir)
            ? string.Empty
            : svnManager.WorkingDir;

        string[] paths = StandaloneFileBrowser.OpenFolderPanel(
            "Choose scope folder", root, false);

        if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
            return;

        string picked = paths[0].Replace('\\', '/').TrimEnd('/');

        if (lockScopeInput != null)
            lockScopeInput.text = picked;
    }

    // ===================================================================
    //  AUTOLOCK
    // ===================================================================

    public void Button_ToggleAutoLock()
    {
        if (!CanHandleAction() || !EnsureBound())
            return;

        SVNAutoLock autoLock = svnManager.GetModule<SVNAutoLock>();
        if (autoLock == null)
        {
            Debug.LogWarning("[LocksPanel] SVNAutoLock module is not registered in SVNManager.");
            return;
        }

        autoLock.Enabled = !autoLock.Enabled;
        string state = autoLock.Enabled
            ? $"<color={SVNColors.StatusAdded}>ON</color>"
            : $"<color={SVNColors.StatusDeleted}>OFF</color>";
        LogToLockPanel($"<color={SVNColors.Info}>[AutoLock]</color> Auto-lock is now: {state}");

        UpdateAutoLockLabel();
    }

    // ================= CZYSZCZENIE WIDOKU =================

    public void Button_ClearLocksView()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        if (svnUI != null && svnUI.LockDisplayArea != null)
            SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, string.Empty, "LOCKS_VIEW", append: false);
    }

    // ===================================================================
    //  ALIASY
    // ===================================================================

    public void Button_LockProtected() => Button_LockProtectedFromInput();
    public void Button_LockProtectedInPath() => Button_LockProtectedFromSelection();
    public void Button_ProtectFilesInPath() => Button_ProtectFilesFromInput();

    // ===================================================================
    //  POMOCNICZE
    // ===================================================================

    private string ResolveScopeFromSelection()
    {
        if (!EnsureBound())
            return null;

        var data = svnManager.GetModule<SVNStatus>()?.GetCurrentData();
        if (data == null)
            return null;

        string root = (svnManager?.WorkingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(root))
            return null;

        foreach (var e in data)
        {
            if (e == null || !e.IsChecked || !e.IsFolder) continue;
            if (string.IsNullOrWhiteSpace(e.FullPath)) continue;
            return e.FullPath.Replace('\\', '/').TrimStart('/');
        }

        foreach (var e in data)
        {
            if (e == null || !e.IsChecked || e.IsFolder) continue;
            if (string.IsNullOrWhiteSpace(e.FullPath)) continue;
            return e.FullPath.Replace('\\', '/').TrimStart('/');
        }

        return null;
    }

    private List<string> GetSelectedFiles()
    {
        var result = new List<string>();
        if (!EnsureBound())
            return result;

        var data = svnManager.GetModule<SVNStatus>()?.GetCurrentData();
        if (data == null)
            return result;

        string root = (svnManager?.WorkingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrEmpty(root))
            return result;

        foreach (var e in data)
        {
            if (e == null || e.IsFolder || !e.IsChecked) continue;
            if (string.IsNullOrWhiteSpace(e.FullPath)) continue;

            string p = e.FullPath.Replace('\\', '/').TrimStart('/');
            string abs = p.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)
                ? p
                : root + "/" + p;

            result.Add(SvnRunner.ForceCleanPath(abs));
        }

        return result;
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown || ex == null)
            return;

        try { SVNLogBridge.LogException(ex); }
        catch { }
    }
}
