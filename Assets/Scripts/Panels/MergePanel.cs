using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using TMPro;
using UnityEngine;

public class MergePanel : MonoBehaviour
{
    private SVNManager _svnManager;
    private SVNUI _svnUI;
    private SVNMerge _mergeModule;

    private bool _isDestroyed;
    private bool _eventsSubscribed;
    private int _sessionVersion;
    private CancellationTokenSource _enableCts;

    private void Awake()
    {
        _isDestroyed = false;
        ResolveReferences();
    }

    private void OnEnable()
    {
        _isDestroyed = false;

        if (SVNLogBridge.IsShuttingDown)
            return;

        if (_svnManager == null || _mergeModule == null)
            ResolveReferences();

        try { SvnPathSettingsOperations.RefreshPathStatus(_svnUI); }
        catch (Exception ex) { LogExceptionSafe(ex); }

        SubscribeEvents();
        ClearMergeUI();

        int version = BumpSessionVersion();
        CancelEnableWait();
        _enableCts = new CancellationTokenSource();

        _ = OnEnableAsync(version, _enableCts.Token);
    }

    private async Task OnEnableAsync(int version, CancellationToken token)
    {
        try
        {
            if (_svnManager != null && string.IsNullOrEmpty(_svnManager.WorkingDir) && _svnManager.IsProcessing)
            {
                while (_svnManager != null && _svnManager.IsProcessing && IsSessionActive(version, token))
                {
                    await Task.Yield();
                }
            }

            if (!IsSessionActive(version, token))
                return;

            if (!string.IsNullOrEmpty(_svnManager?.WorkingDir) && _mergeModule != null)
            {
                await RefreshBranchDropdownAsync(force: false, token: token).ConfigureAwait(false);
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

    private void SubscribeEvents()
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        if (_mergeModule != null)
        {
            _mergeModule.OnDryRunCompleted -= HandleDryRunResult;
            _mergeModule.OnDryRunCompleted += HandleDryRunResult;
        }

        if (_svnManager != null)
        {
            _svnManager.OnProjectChanged -= OnProjectChanged;
            _svnManager.OnProjectChanged += OnProjectChanged;
        }

        if (_svnUI?.MergeBranchesDropdown != null)
        {
            _svnUI.MergeBranchesDropdown.onValueChanged.RemoveListener(OnBranchSelected);
            _svnUI.MergeBranchesDropdown.onValueChanged.AddListener(OnBranchSelected);
        }

        if (_svnUI?.MergeSourceInput != null)
        {
            _svnUI.MergeSourceInput.onEndEdit.RemoveListener(OnManualSourceInput);
            _svnUI.MergeSourceInput.onEndEdit.AddListener(OnManualSourceInput);
        }

        _eventsSubscribed = true;
    }

    private void OnDisable()
    {
        BumpSessionVersion();
        CancelEnableWait();
        UnsubscribeEvents();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        BumpSessionVersion();
        CancelEnableWait();
        UnsubscribeEvents();

        _svnUI = null;
        _svnManager = null;
        _mergeModule = null;
    }

    private void ResolveReferences()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_svnUI == null)
            _svnUI = SVNUI.Instance;

        if (_svnManager == null)
            _svnManager = SVNManager.Instance;

        if (_svnManager == null)
        {
            LogErrorSafe("[MergePanel] SVNManager.Instance is null. Merge functionality will not work.");
            return;
        }

        if (_mergeModule == null)
        {
            _mergeModule = _svnManager.GetModule<SVNMerge>();
            if (_mergeModule == null)
                LogErrorSafe("[MergePanel] SVNMerge module not found.");
        }
    }

    private bool EnsureReady()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return false;

        if (_mergeModule != null && _svnManager != null)
            return true;

        ResolveReferences();
        return !_isDestroyed && !SVNLogBridge.IsShuttingDown && _mergeModule != null && _svnManager != null;
    }

    public void OnBranchSelected(int index)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_svnUI?.MergeBranchesDropdown == null) return;
        if (_svnUI.MergeBranchesDropdown.options.Count == 0) return;
        if (index < 0 || index >= _svnUI.MergeBranchesDropdown.options.Count) return;

        string selectedName = _svnUI.MergeBranchesDropdown.options[index].text;
        if (!string.IsNullOrWhiteSpace(selectedName) && _svnUI.MergeSourceInput != null)
            _svnUI.MergeSourceInput.text = selectedName;
    }

    private void OnManualSourceInput(string input)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_svnUI?.MergeBranchesDropdown == null || string.IsNullOrWhiteSpace(input)) return;

        string trimmedInput = input.Trim();

        int index = _svnUI.MergeBranchesDropdown.options.FindIndex(
            o => string.Equals(o.text, trimmedInput, StringComparison.OrdinalIgnoreCase));

        if (index >= 0 && _svnUI.MergeBranchesDropdown.value != index)
        {
            _svnUI.MergeBranchesDropdown.value = index;
        }
    }

    private void OnProjectChanged(SVNProject project)
    {
        if (project == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        SafeFireAndForget(() => RefreshBranchDropdownAsync(force: true));
    }

    private void UnsubscribeEvents()
    {
        if (!_eventsSubscribed && _mergeModule == null && _svnManager == null && _svnUI == null)
            return;

        if (_mergeModule != null)
        {
            try { _mergeModule.OnDryRunCompleted -= HandleDryRunResult; }
            catch { }
        }

        if (_svnManager != null)
        {
            try { _svnManager.OnProjectChanged -= OnProjectChanged; }
            catch { }
        }

        if (_svnUI?.MergeBranchesDropdown != null)
        {
            try { _svnUI.MergeBranchesDropdown.onValueChanged.RemoveListener(OnBranchSelected); }
            catch { }
        }

        if (_svnUI?.MergeSourceInput != null)
        {
            try { _svnUI.MergeSourceInput.onEndEdit.RemoveListener(OnManualSourceInput); }
            catch { }
        }

        _eventsSubscribed = false;
    }

    #region UI Button Methods

    public void Button_CancelMerge() { if (EnsureReady()) SafeFireAndForget(() => _mergeModule.CancelMerge()); }
    public void Button_RefreshBranchDropdown() { if (EnsureReady()) SafeFireAndForget(() => RefreshBranchDropdownAsync(force: true)); }
    public void Button_Compare() { if (EnsureReady()) SafeFireAndForget(() => _mergeModule.CompareWithTrunk()); }
    public void Button_SyncWithTrunk() { if (EnsureReady()) SafeFireAndForget(AutoSyncAsync); }
    public void Button_RepairMergeHistory() { if (EnsureReady()) SafeFireAndForget(() => _mergeModule.RepairMergeHistory()); }
    public void Button_ForceMergeFromTrunk() { if (EnsureReady()) SafeFireAndForget(ForceMergeFromTrunkAsync); }
    public void Button_DryRunMerge() { if (EnsureReady()) SafeFireAndForget(DryRunMergeAsync); }
    public void Button_ConfirmMerge() { if (EnsureReady()) SafeFireAndForget(ConfirmMergeAsync); }
    public void Button_CancelLocalMerge() { if (EnsureReady()) SafeFireAndForget(() => _mergeModule.CancelLocalMerge()); }
    public void Button_RevertToHead() { if (EnsureReady()) SafeFireAndForget(() => _mergeModule.RevertToHead()); }
    public void Button_UndoMerge() { if (EnsureReady()) SafeFireAndForget(() => _mergeModule.UndoLastMerge()); }
    public void Button_CherryPickConfirm() { if (EnsureReady()) SafeFireAndForget(CherryPickAsync); }
    public void Button_CherryPickDryRun() { if (EnsureReady()) SafeFireAndForget(CherryPickDryRunAsync); }

    #endregion

    public void Button_ValidateAncestry()
    {
        if (!EnsureReady())
            return;

        try { _svnManager?.GetModule<SVNSettings>()?.ValidateAncestry(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_OpenPathSettings()
    {
        if (!EnsureReady())
            return;

        try { _svnManager?.PanelHandler?.Button_OpenSettings(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    private async void SafeFireAndForget(Func<Task> operation)
    {
        if (operation == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Anulowanie operacji jest oczekiwane.
        }
        catch (Exception ex)
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            LogErrorSafe($"[MergePanel] Unhandled exception: {ex.Message}");
            try { Debug.LogException(ex, this); }
            catch { }
        }
    }

    private async Task RefreshBranchDropdownAsync(bool force = true, CancellationToken token = default)
    {
        if (!EnsureReady() || token.IsCancellationRequested) return;
        if (_svnUI?.MergeBranchesDropdown == null) return;

        try
        {
            string[] branches = await _mergeModule.FetchAvailableBranches(force).ConfigureAwait(false);
            if (token.IsCancellationRequested || _isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            var options = new List<string> { "trunk" };
            if (branches != null)
            {
                foreach (string b in branches)
                {
                    string clean = b?.TrimEnd('/');
                    if (!string.IsNullOrEmpty(clean) && !clean.Equals("trunk", StringComparison.OrdinalIgnoreCase))
                        options.Add(clean);
                }
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                try
                {
                    if (_isDestroyed || SVNLogBridge.IsShuttingDown || token.IsCancellationRequested || _svnUI?.MergeBranchesDropdown == null)
                    {
                        tcs.SetResult(false);
                        return;
                    }

                    string currentSelection = null;
                    if (_svnUI.MergeBranchesDropdown.options.Count > 0 &&
                        _svnUI.MergeBranchesDropdown.value >= 0 &&
                        _svnUI.MergeBranchesDropdown.value < _svnUI.MergeBranchesDropdown.options.Count)
                    {
                        currentSelection = _svnUI.MergeBranchesDropdown.options[_svnUI.MergeBranchesDropdown.value].text;
                    }

                    _svnUI.MergeBranchesDropdown.ClearOptions();
                    _svnUI.MergeBranchesDropdown.AddOptions(options);

                    int indexToSelect = 0;

                    if (force && !string.IsNullOrEmpty(currentSelection))
                    {
                        int foundIndex = options.FindIndex(o => string.Equals(o, currentSelection, StringComparison.OrdinalIgnoreCase));
                        if (foundIndex >= 0) indexToSelect = foundIndex;
                    }

                    _svnUI.MergeBranchesDropdown.value = indexToSelect;
                    _svnUI.MergeBranchesDropdown.RefreshShownValue();

                    if (_svnUI.MergeSourceInput != null)
                    {
                        _svnUI.MergeSourceInput.text = options[indexToSelect];
                    }

                    tcs.SetResult(true);
                }
                catch (Exception ex)
                {
                    if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                        Debug.LogError($"[MergePanel] UI Update Error: {ex.Message}");
                    tcs.SetResult(false);
                }
            });

            await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Anulowanie.
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                LogErrorSafe($"[MergePanel] Refresh failed: {ex.Message}");
        }
    }

    private async Task DryRunMergeAsync()
    {
        if (!EnsureReady()) return;

        HandleDryRunResult(new SVNMerge.MergeFileResult());
        string source = GetSafeSource();
        if (string.IsNullOrEmpty(source)) return;

        try
        {
            await _mergeModule.ExecuteMerge(source, true).ConfigureAwait(false);
        }
        finally
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                await RefreshBranchDropdownAsync().ConfigureAwait(false);
        }
    }

    private async Task ConfirmMergeAsync()
    {
        if (!EnsureReady()) return;

        HandleDryRunResult(new SVNMerge.MergeFileResult());
        string source = GetSafeSource();
        if (string.IsNullOrEmpty(source)) return;

        try
        {
            await _mergeModule.ExecuteMerge(source, false).ConfigureAwait(false);
        }
        finally
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                await RefreshBranchDropdownAsync().ConfigureAwait(false);
        }
    }

    private async Task ForceMergeFromTrunkAsync()
    {
        if (!EnsureReady()) return;

        try
        {
            await _mergeModule.ForceMergeFromTrunk().ConfigureAwait(false);
        }
        finally
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                await RefreshBranchDropdownAsync().ConfigureAwait(false);
        }
    }

    private async Task AutoSyncAsync()
    {
        if (!EnsureReady()) return;

        HandleDryRunResult(new SVNMerge.MergeFileResult());

        string source = GetSafeSource();
        if (string.IsNullOrWhiteSpace(source)) return;

        string currentUrl = await SvnRunner.GetRepoUrlAsync(_svnManager.WorkingDir).ConfigureAwait(false);
        if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

        SVNLogBridge.LogLine($"[AutoSync] Current: {currentUrl}");
        SVNLogBridge.LogLine($"[AutoSync] Source : {source}");

        await _mergeModule.ExecuteMerge(source, false).ConfigureAwait(false);
    }

    #region Cherry-Pick Methods

    private async Task CherryPickAsync()
    {
        if (!EnsureReady()) return;

        string source = GetSafeSourceWithFallback();
        string revision = GetCherryPickRevision();

        if (string.IsNullOrEmpty(source))
        {
            _mergeModule.LogErrorLocal("[Cherry-Pick] Select source (e.g. trunk or branch name).");
            return;
        }

        if (string.IsNullOrEmpty(revision))
        {
            _mergeModule.LogErrorLocal("[Cherry-Pick] Wpisz numer rewizji (np. 150) lub zakres (np. 140:150).");
            return;
        }

        HandleDryRunResult(new SVNMerge.MergeFileResult());

        try
        {
            await SvnMergeOperations.CherryPickMergeAsync(_mergeModule, source, revision, isDryRun: false).ConfigureAwait(false);
        }
        finally
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                await RefreshBranchDropdownAsync().ConfigureAwait(false);
        }
    }

    private async Task CherryPickDryRunAsync()
    {
        if (!EnsureReady()) return;

        string source = GetSafeSourceWithFallback();
        string revision = GetCherryPickRevision();

        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(revision))
        {
            if (string.IsNullOrEmpty(source)) _mergeModule.LogErrorLocal("[Cherry-Pick Dry-Run] Select source.");
            if (string.IsNullOrEmpty(revision)) _mergeModule.LogErrorLocal("[Cherry-Pick Dry-Run] Enter revision.");
            return;
        }

        HandleDryRunResult(new SVNMerge.MergeFileResult());

        try
        {
            await SvnMergeOperations.CherryPickMergeAsync(_mergeModule, source, revision, isDryRun: true).ConfigureAwait(false);
        }
        finally
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                await RefreshBranchDropdownAsync().ConfigureAwait(false);
        }
    }

    private string GetCherryPickRevision() => _svnUI?.MergeCherryPickRevisionInput?.text?.Trim() ?? string.Empty;

    private string GetSafeSourceWithFallback()
    {
        string source = _svnUI?.MergeSourceInput?.text?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(source) && _svnUI?.MergeBranchesDropdown != null)
        {
            int idx = _svnUI.MergeBranchesDropdown.value;
            if (idx >= 0 && idx < _svnUI.MergeBranchesDropdown.options.Count)
            {
                source = _svnUI.MergeBranchesDropdown.options[idx].text;
            }
        }

        return source;
    }

    private string GetSafeSource() => _svnUI?.MergeSourceInput?.text?.Trim() ?? string.Empty;

    #endregion

    private void HandleDryRunResult(SVNMerge.MergeFileResult result)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            if (_svnUI?.MergeFilesContainer == null || _svnUI.MergeFileItemPrefab == null) return;

            for (int i = _svnUI.MergeFilesContainer.childCount - 1; i >= 0; i--)
            {
                Transform child = _svnUI.MergeFilesContainer.GetChild(i);
                if (child != null) Destroy(child.gameObject);
            }

            if (result == null) return;

            if (result.RealChanges > 0 || result.Conflicts > 0)
            {
                var headerObj = new GameObject("MergeSummaryHeader", typeof(RectTransform), typeof(TextMeshProUGUI));
                headerObj.transform.SetParent(_svnUI.MergeFilesContainer, false);

                var rectTransform = headerObj.GetComponent<RectTransform>();
                rectTransform.anchorMin = new Vector2(0, 1);
                rectTransform.anchorMax = new Vector2(1, 1);
                rectTransform.pivot = new Vector2(0.5f, 1);
                rectTransform.sizeDelta = new Vector2(0, 25);

                var headerText = headerObj.GetComponent<TextMeshProUGUI>();
                headerText.richText = true;
                headerText.fontSize = 13;
                headerText.textWrappingMode = TextWrappingModes.NoWrap;

                string summary = $"<b>Files to change: {result.RealChanges}</b>  |  " +
                                 $"<color={SVNColors.StatusAdded}>Added: {result.Added}</color>  |  " +
                                 $"<color={SVNColors.Warning}>Updated: {result.Updated}</color>  |  " +
                                 $"<color={SVNColors.StatusModified}>Deleted: {result.Deleted}</color>";

                if (result.Conflicts > 0)
                    summary += $"  |  <color={SVNColors.StatusDeleted}><b>CONFLICTS: {result.Conflicts}</b></color>";

                headerText.text = summary;
            }

            if (result.Files != null)
            {
                foreach (SVNMerge.MergeFileInfo file in result.Files)
                {
                    if (file == null) continue;

                    MergeFileItem item = Instantiate(_svnUI.MergeFileItemPrefab, _svnUI.MergeFilesContainer);
                    item.Setup(file);
                }
            }
        });
    }

    private void ClearMergeUI()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            if (_svnUI?.MergeConsoleText != null)
                SVNLogBridge.UpdateUIField(_svnUI.MergeConsoleText, string.Empty, "MERGE", append: false);

            if (_svnUI?.MergeFilesContainer != null)
            {
                for (int i = _svnUI.MergeFilesContainer.childCount - 1; i >= 0; i--)
                {
                    Transform child = _svnUI.MergeFilesContainer.GetChild(i);
                    if (child != null) Destroy(child.gameObject);
                }
            }
        });
    }

    public async void Button_DetectPathSettings()
    {
        if (!EnsureReady() || string.IsNullOrEmpty(_svnManager?.WorkingDir))
            return;

        try
        {
            SvnPathSettings settings = SvnPathSettings.Load();
            SvnWcInfo wc = await SvnWcInfo.ReadAsync(_svnManager.WorkingDir, CancellationToken.None).ConfigureAwait(false);

            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            settings.RepoRootUrl = wc.RepoRoot;
            settings.AutoDetectRepoRoot = false;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                    return;

                if (_svnUI?.SettingsRepoRootUrlInput != null)
                    _svnUI.SettingsRepoRootUrlInput.text = settings.RepoRootUrl;

                SVNLogBridge.LogLine($"[Detect] Repo root: {settings.RepoRootUrl}");
                SVNLogBridge.LogLine($"[Detect] WC: {wc.RelativeUrl} @ r{wc.Revision}");

                if (wc.IsContainerCheckout(settings))
                {
                    SVNLogBridge.LogLine($"<color={SVNColors.Warning}>[Detect] Warning: WC siedzi na '{wc.RelativeUrl}' (root/kontener).</color>");
                    SVNLogBridge.LogLine($"<color={SVNColors.Warning}>Ustaw 'WC anchor' na 'trunk' albo zrób checkout ^/{settings.TrunkRepoPath}</color>");
                }
                else
                {
                    SVNLogBridge.LogLine($"<color={SVNColors.StatusAdded}>[Detect] WC jest poprawnie zakotwiczony na branchu.</color>");
                }

                settings.Save();
                SVNLogBridge.LogLine("[Detect] Settings saved to ProjectSettings/SvnPathSettings.json");
            });
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
            {
                LogErrorSafe($"[Detect] Error: {ex.Message}");
                try { Debug.LogException(ex, this); }
                catch { }
            }
        }
    }

    private int BumpSessionVersion() => Interlocked.Increment(ref _sessionVersion);

    private bool IsSessionActive(int version, CancellationToken token)
    {
        return !_isDestroyed &&
               !SVNLogBridge.IsShuttingDown &&
               !token.IsCancellationRequested &&
               this != null &&
               gameObject.activeInHierarchy &&
               version == _sessionVersion;
    }

    private void CancelEnableWait()
    {
        if (_enableCts == null)
            return;

        try { _enableCts.Cancel(); }
        catch { }

        try { _enableCts.Dispose(); }
        catch { }

        _enableCts = null;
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
