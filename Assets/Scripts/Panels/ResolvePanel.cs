using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class ResolvePanel : MonoBehaviour
{
    private const int MaxWaitForWorkingDirMs = 10000;
    private const int WorkingDirPollStepMs = 100;
    private const float PurgeConfirmWindowSeconds = 5f;
    private const int BackupRetentionMaxDays = 3650;
    private const double BackupCapMaxGB = 1024;

    private SVNManager _svnManager;
    private SVNResolve _resolveModule;
    private SVNExternal _externalModule;

    private volatile bool _isRefreshing;
    private bool _isDestroyed;
    private bool _backupControlsWired;
    private int _sessionVersion;
    private CancellationTokenSource _panelLifecycleCts;

    private void Awake()
    {
        _isDestroyed = false;
        ResolveReferences();
        WireBackupControls();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        int version = Interlocked.Increment(ref _sessionVersion);

        if (SVNLogBridge.IsShuttingDown)
            return;

        if (_svnManager == null || _resolveModule == null)
            ResolveReferences();
        else
            SyncBackupControls();

        WireBackupControls();

        CancellationTokenSource previousCts = ReplaceLifecycleCts();
        ScheduleSafeDispose(previousCts, delayMs: 1000);

        CancellationToken token = _panelLifecycleCts.Token;
        _ = OnEnableAsync(version, token);
    }

    private async Task OnEnableAsync(int version, CancellationToken token)
    {
        try
        {
            await WaitForWorkingDirIfNeeded(version, token).ConfigureAwait(false);

            if (!IsSessionActive(version, token))
                return;

            if (!string.IsNullOrEmpty(_svnManager?.WorkingDir))
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (IsSessionActive(version, token))
                        TriggerSafeRefresh(version, token);
                });
            }
        }
        catch (OperationCanceledException)
        {
            // Anulowanie przy wyłączeniu panelu lub shutdownie.
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
    }

    private void OnDisable()
    {
        Interlocked.Increment(ref _sessionVersion);
        _purgeArmedUntil = -1f;

        CancellationTokenSource cts = _panelLifecycleCts;
        _panelLifecycleCts = null;

        if (cts != null)
        {
            CancelTokenSourceSafe(cts);
            ScheduleSafeDispose(cts, delayMs: 1000);
        }
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        _purgeArmedUntil = -1f;

        CancellationTokenSource cts = _panelLifecycleCts;
        _panelLifecycleCts = null;
        if (cts != null)
        {
            CancelTokenSourceSafe(cts);
            DisposeTokenSourceSafe(cts);
        }

        UnwireBackupControls();

        _svnManager = null;
        _resolveModule = null;
        _externalModule = null;
    }

    private async Task WaitForWorkingDirIfNeeded(int version, CancellationToken token)
    {
        if (_svnManager == null)
            return;

        int waitedMs = 0;

        while (IsSessionActive(version, token)
               && string.IsNullOrEmpty(_svnManager.WorkingDir)
               && _svnManager.IsProcessing
               && waitedMs < MaxWaitForWorkingDirMs)
        {
            await Task.Delay(WorkingDirPollStepMs, token).ConfigureAwait(false);
            waitedMs += WorkingDirPollStepMs;
        }
    }

    private void TriggerSafeRefresh(int version, CancellationToken token)
    {
        if (!IsSessionActive(version, token) || _isRefreshing)
            return;

        if (_resolveModule == null)
        {
            ResolveReferences();
            if (_resolveModule == null)
                return;
        }

        _ = RefreshConflictListAsync(version, token);
    }

    private async Task RefreshConflictListAsync(int version, CancellationToken token)
    {
        if (_isRefreshing || _resolveModule == null)
            return;

        _isRefreshing = true;
        try
        {
            await _resolveModule.AutoRefreshConflictListAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Anulowanie jest oczekiwane.
        }
        catch (Exception ex)
        {
            if (IsSessionActive(version, token))
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (IsSessionActive(version, token))
                        SVNLogBridge.LogLine($"<color={SVNColors.Warning}>[ResolvePanel] Refresh failed: {ex.Message}</color>");
                });
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void ResolveReferences()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_svnManager == null)
            _svnManager = SVNManager.Instance;

        if (_svnManager == null)
            return;

        if (_resolveModule == null)
            _resolveModule = _svnManager.GetModule<SVNResolve>();

        if (_externalModule == null)
            _externalModule = _svnManager.GetModule<SVNExternal>();

        SyncBackupControls();
    }

    private bool CanExecute()
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return false;

        if (_resolveModule == null)
            ResolveReferences();

        if (_resolveModule == null)
            return false;

        return !_resolveModule.IsResolveBusy && !_isRefreshing;
    }

    public void Button_RefreshConflicts()
    {
        if (!CanExecute() || _panelLifecycleCts == null)
            return;

        TriggerSafeRefresh(_sessionVersion, _panelLifecycleCts.Token);
    }

    public void Button_OpenInEditor() { if (CanExecute()) InvokeResolve(m => m.OpenInEditor()); }
    public void Button_MarkAsResolved() { if (CanExecute()) InvokeResolve(m => m.MarkAsResolved()); }
    public void Button_ResolveTheirs() { if (CanExecute()) InvokeResolve(m => m.ResolveTheirs()); }
    public void Button_ResolveMine() { if (CanExecute()) InvokeResolve(m => m.ResolveMine()); }
    public void Button_DeleteAllObstructions() { if (CanExecute()) InvokeResolve(m => m.DeleteAllObstructions()); }
    public void Button_ResolveAllTheirs() { if (CanExecute()) InvokeResolve(m => m.ResolveAllTheirs()); }
    public void Button_ResolveAllMine() { if (CanExecute()) InvokeResolve(m => m.ResolveAllMine()); }

    public void Button_ResolveFilePath()
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return;

        if (_externalModule == null)
            ResolveReferences();

        try { _externalModule?.BrowseResolveFilePath(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    // Tree — single reliable action per strategy. Under the hood each of these
    // delegates to the force core (Phase 1: standard resolve, Phase 3: structural
    // fallback).
    public void Button_ResolveAllTreeMine() { if (CanExecute()) InvokeResolve(m => m.ResolveAllTreeMine()); }
    public void Button_ResolveAllTreeTheirs() { if (CanExecute()) InvokeResolve(m => m.ResolveAllTreeTheirs()); }
    public void Button_ResolveAllTreeBase() { if (CanExecute()) InvokeResolve(m => m.ResolveAllTreeBase()); }

    public void Button_CancelResolve()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
            ResolveReferences();

        try { _resolveModule?.CancelResolve(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    private void InvokeResolve(Action<SVNResolve> action)
    {
        if (action == null || _resolveModule == null)
            return;

        try { action(_resolveModule); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    #region Backup controls

    [SerializeField] private Toggle BackupEnabledToggle;
    [SerializeField] private TMP_InputField BackupRetentionInput;
    [SerializeField] private TMP_InputField BackupCapInput;

    private float _purgeArmedUntil = -1f;

    private void WireBackupControls()
    {
        if (_backupControlsWired)
            return;

        if (BackupEnabledToggle != null)
        {
            BackupEnabledToggle.onValueChanged.RemoveListener(Toggle_BackupEnabled);
            BackupEnabledToggle.onValueChanged.AddListener(Toggle_BackupEnabled);
        }
        if (BackupRetentionInput != null)
        {
            BackupRetentionInput.onEndEdit.RemoveListener(Input_BackupRetentionEndEdit);
            BackupRetentionInput.onEndEdit.AddListener(Input_BackupRetentionEndEdit);
        }
        if (BackupCapInput != null)
        {
            BackupCapInput.onEndEdit.RemoveListener(Input_BackupCapEndEdit);
            BackupCapInput.onEndEdit.AddListener(Input_BackupCapEndEdit);
        }

        _backupControlsWired = true;
    }

    private void UnwireBackupControls()
    {
        if (!_backupControlsWired)
            return;

        if (BackupEnabledToggle != null)
        {
            try { BackupEnabledToggle.onValueChanged.RemoveListener(Toggle_BackupEnabled); }
            catch { }
        }
        if (BackupRetentionInput != null)
        {
            try { BackupRetentionInput.onEndEdit.RemoveListener(Input_BackupRetentionEndEdit); }
            catch { }
        }
        if (BackupCapInput != null)
        {
            try { BackupCapInput.onEndEdit.RemoveListener(Input_BackupCapEndEdit); }
            catch { }
        }

        _backupControlsWired = false;
    }

    public void Button_BackupInfo()
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
            ResolveReferences();

        InvokeResolve(m => m.ShowBackupInfo());
    }

    public void Button_CleanBackups()
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
            ResolveReferences();

        InvokeResolve(m => m.CleanBackups());
    }

    public void Button_OpenBackupFolder()
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
            ResolveReferences();

        InvokeResolve(m => m.OpenBackupFolder());
    }

    public void Button_PurgeAllBackups()
    {
        if (!CanExecute())
            return;

        if (Time.unscaledTime < _purgeArmedUntil)
        {
            _purgeArmedUntil = -1f;
            InvokeResolve(m => m.PurgeAllBackups());
        }
        else
        {
            _purgeArmedUntil = Time.unscaledTime + PurgeConfirmWindowSeconds;
            SVNLogBridge.LogLine(
                $"<color={SVNColors.StatusDeleted}><b>[Backup] PURGE ALL?</b> Click again within 5s to confirm — " +
                "deletes ALL backups permanently. Source files in the working copy are NOT touched.</color>");
        }
    }

    public void Toggle_BackupEnabled(bool enabled)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
        {
            ResolveReferences();
            if (_resolveModule == null)
                return;
        }

        try { _resolveModule.SetBackupEnabled(enabled); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Input_BackupRetentionEndEdit(string raw)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
        {
            ResolveReferences();
            if (_resolveModule == null)
                return;
        }

        string text = raw?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            SyncBackupControls();
            return;
        }

        if (text.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            _resolveModule.SetBackupRetentionDays(0);
            SyncBackupControls();
            return;
        }

        if (!TryParseFlexible(text, out double days))
        {
            SVNLogBridge.LogLine($"<color={SVNColors.Warning}>[Backup] Invalid retention — enter days (e.g. 14) or 0 = off.</color>");
            SyncBackupControls();
            return;
        }

        if (days < 0) days = 0;
        if (days > BackupRetentionMaxDays) days = BackupRetentionMaxDays;

        _resolveModule.SetBackupRetentionDays((int)Math.Round(days));
        SyncBackupControls();
    }

    public void Input_BackupCapEndEdit(string raw)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_resolveModule == null)
        {
            ResolveReferences();
            if (_resolveModule == null)
                return;
        }

        string text = raw?.Trim();

        if (string.IsNullOrEmpty(text))
        {
            SyncBackupControls();
            return;
        }

        if (text.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            _resolveModule.SetBackupMaxSizeMB(0);
            SyncBackupControls();
            return;
        }

        if (!TryParseFlexible(text, out double gb))
        {
            SVNLogBridge.LogLine($"<color={SVNColors.Warning}>[Backup] Invalid cap — enter GB (e.g. 10) or 0 = no cap.</color>");
            SyncBackupControls();
            return;
        }

        if (gb < 0) gb = 0;
        if (gb > BackupCapMaxGB) gb = BackupCapMaxGB;

        _resolveModule.SetBackupMaxSizeMB((int)Math.Round(gb * 1024));
        SyncBackupControls();
    }

    private static bool TryParseFlexible(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return true;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
    }

    private void SyncBackupControls()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || _resolveModule == null)
            return;

        if (BackupEnabledToggle != null)
            BackupEnabledToggle.SetIsOnWithoutNotify(_resolveModule.IsBackupEnabled);

        if (BackupRetentionInput != null)
            BackupRetentionInput.SetTextWithoutNotify(
                _resolveModule.GetBackupRetentionDays().ToString(CultureInfo.InvariantCulture));

        if (BackupCapInput != null)
        {
            int mb = _resolveModule.GetBackupMaxSizeMB();
            BackupCapInput.SetTextWithoutNotify(
                mb <= 0 ? "0" : (mb / 1024.0).ToString("0.##", CultureInfo.InvariantCulture));
        }
    }

    #endregion

    private CancellationTokenSource ReplaceLifecycleCts()
    {
        CancellationTokenSource oldCts = _panelLifecycleCts;
        _panelLifecycleCts = new CancellationTokenSource();
        return oldCts;
    }

    private bool IsSessionActive(int version, CancellationToken token)
    {
        return !_isDestroyed &&
               !SVNLogBridge.IsShuttingDown &&
               !token.IsCancellationRequested &&
               this != null &&
               gameObject.activeInHierarchy &&
               version == _sessionVersion;
    }

    private static void CancelTokenSourceSafe(CancellationTokenSource cts)
    {
        if (cts == null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch { }
    }

    private static void DisposeTokenSourceSafe(CancellationTokenSource cts)
    {
        if (cts == null)
            return;

        try { cts.Dispose(); }
        catch { }
    }

    private static void ScheduleSafeDispose(CancellationTokenSource cts, int delayMs)
    {
        if (cts == null)
            return;

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delayMs).ConfigureAwait(false); }
            catch { }
            finally { DisposeTokenSourceSafe(cts); }
        });
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown || ex == null)
            return;

        try { SVNLogBridge.LogException(ex); }
        catch { }
    }
}
