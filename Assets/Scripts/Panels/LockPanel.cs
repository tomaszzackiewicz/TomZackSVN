using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using TMPro;
using UnityEngine;

/// <summary>
/// Panel LOCKÓW — tabela obcych locków (Steal/Break).
///
/// === TRZY ŚCIEŻKI ODŚWIEŻANIA (jedna prawda: lock cache w SVNManager):
///  1. RĘCZNY (przycisk Refresh / ogon Steal-Break): RefreshAllAsync —
///     JEDNO svn status -u → lock cache (preloaded, x0 odpytań) → tabela
///     → RaiseRepositoryStateChanged (sygnał dla pozostałych paneli).
///  2. EVENT (poll z SVNPollingService co 30 s / akcje modułów):
///     OnRepositoryStateChanged → RebuildLocksTableFromCache — tabela
///     Z CACHE (zero svn!), rebuild TYLKO przy zmianie fingerprintu.
///  3. ZMIANA PROJEKTU: natychmiastowe czyszczenie + pełny cykl po 0.75 s
///     (kaskada przełączania WorkingDir musi się uspokoić).
///
///  Zero wołań panel→panel. Timer pollingu mieszka w SVNPollingService.
/// </summary>
public class LockPanel : MonoBehaviour
{
    private static readonly TimeSpan ProjectSwitchDelay = TimeSpan.FromSeconds(0.75);

    [Header("UI References")]
    [SerializeField] private GameObject lockEntryPrefab;
    [SerializeField] private Transform locksContainer;
    [SerializeField] private TMP_Text stealLockConsole;

    private bool isProcessing;
    private bool _isDestroyed;
    private bool _eventsSubscribed;
    private int _sessionVersion;

    private SVNUI svnUI;
    private SVNManager svnManager;
    private CancellationTokenSource _switchCts;

    private string _lastLocksFingerprint;   // gate rebuildów z cache
    private int _lastForeignLocksCount = -1;

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void OnEnable()
    {
        _isDestroyed = false;

        if (!Application.isPlaying || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        SubscribeEvents();

        int version = BumpSessionVersion();
        _ = OnEnableAsync(version);
    }

    private async Task OnEnableAsync(int version)
    {
        try
        {
            if (svnManager != null && string.IsNullOrEmpty(svnManager.WorkingDir) && svnManager.IsProcessing)
            {
                LogToPanel($"<color={SVNColors.Warning}>[System]</color> Waiting for project initialization...", append: false);

                while (svnManager != null && svnManager.IsProcessing && IsSessionActive(version))
                {
                    await Task.Yield();
                }
            }

            if (!IsSessionActive(version))
                return;

            if (!string.IsNullOrEmpty(svnManager?.WorkingDir))
            {
                await RefreshAllAsync(version);
            }
            else
            {
                LogToPanel($"<color={SVNColors.Warning}>[System]</color> No project loaded.", append: false);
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
        BumpSessionVersion();
        CancelSwitchDelay();
        UnsubscribeEvents();

        ClearContainer();
        _lastLocksFingerprint = null;   // zamknięty panel = stan nieznany
        _lastForeignLocksCount = -1;
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        BumpSessionVersion();
        CancelSwitchDelay();
        UnsubscribeEvents();
        svnUI = null;
        svnManager = null;
    }

    // ================= ZMIANA PROJEKTU =================

    private void OnProjectChangedHandler(SVNProject project)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int version = BumpSessionVersion();
        CancelSwitchDelay();

        CancellationTokenSource cts = new CancellationTokenSource();
        _switchCts = cts;
        CancellationToken token = cts.Token;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (!IsSessionActive(version) || token.IsCancellationRequested)
                return;

            ClearContainer();
            _lastLocksFingerprint = null;
            _lastForeignLocksCount = -1;
            LogToPanel($"<color={SVNColors.Warning}>[System]</color> Project changed — reloading locks...", append: false);

            _ = RefreshAfterProjectSwitchAsync(version, token);
        });
    }

    private async Task RefreshAfterProjectSwitchAsync(int version, CancellationToken token)
    {
        try
        {
            await Task.Delay(ProjectSwitchDelay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            return;
        }

        if (token.IsCancellationRequested || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (!IsSessionActive(version) || token.IsCancellationRequested)
                return;

            _ = RefreshAllAsync(version);   // nowe WC: locks + cache + event
        });
    }

    // ================= EVENT: repository state =================
    // Źródła: SVNPollingService (poll co 30 s), akcje modułów
    // (lock/unlock/protect...), własny RefreshAllAsync (fingerprint już
    // ustawiony → handler robi skip — zero podwójnego rebuildu).

    private void OnRepositoryStateChangedHandler()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int version = _sessionVersion;

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (!IsSessionActive(version))
                return;

            RebuildLocksTableFromCache();
        });
    }

    private void RebuildLocksTableFromCache()
    {
        if (isProcessing || !Application.isPlaying || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!EnsureBound())
            return;

        var locks = svnManager?.LockCache?.Locks;
        if (locks == null)
            return;

        string me = (svnManager.CurrentUserName ?? "NULL").Trim().ToLowerInvariant();

        var othersLocks = new List<SVNLockDetails>();
        foreach (var kv in locks)
        {
            SVNLockDetails l = kv.Value;
            if (l == null || string.IsNullOrEmpty(l.Owner))
                continue;

            if (string.Equals(l.Owner.Trim(), me, StringComparison.OrdinalIgnoreCase))
                continue;

            othersLocks.Add(l);
        }

        string fingerprint = ComputeFingerprint(othersLocks);

        // Baseline bez szumu (pierwszy event przy pustym stanie):
        if (_lastLocksFingerprint == null && othersLocks.Count == 0)
        {
            _lastLocksFingerprint = fingerprint;
            _lastForeignLocksCount = 0;
            return;
        }

        if (string.Equals(fingerprint, _lastLocksFingerprint, StringComparison.Ordinal))
            return;   // nic się nie zmieniło — cisza

        ClearContainer();
        if (othersLocks.Count > 0)
            Populate(othersLocks);

        LogToPanel(_lastForeignLocksCount >= 0
            ? $"<color={SVNColors.Info}>[Sync]</color> Foreign locks {_lastForeignLocksCount} -> {othersLocks.Count} — tables updated"
            : $"<color={SVNColors.Info}>[Sync]</color> Foreign locks: {othersLocks.Count} — tables updated");

        _lastLocksFingerprint = fingerprint;
        _lastForeignLocksCount = othersLocks.Count;
    }

    // ================= REFRESH — pełny cykl (ręczny) =================

    /// <summary>Przycisk „Refresh" — pełny cykl (locks + cache + event).</summary>
    public void Button_RefreshAll()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        _ = RefreshAllAsync(_sessionVersion);
    }

    /// <summary>ALIAS pod stary binding — identyczne zachowanie.</summary>
    public void Button_RefreshLocks() => Button_RefreshAll();

    /// <summary>
    /// Pełny cykl: JEDNO svn status -u → lock cache (preloaded) → tabela →
    /// JEDEN event.
    /// </summary>
    private async Task RefreshAllAsync(int expectedVersion)
    {
        if (isProcessing || !Application.isPlaying || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!EnsureBound())
        {
            LogToPanel($"<color={SVNColors.Warning}>[Refresh]</color> SVNManager unavailable.", append: false);
            return;
        }

        isProcessing = true;
        LogToPanel($"<color={SVNColors.StatusDeleted}>[Refresh]</color> Syncing with server...", append: false);
        ClearContainer();

        try
        {
            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync();

            if (!IsSessionActive(expectedVersion))
                return;

            SVNLock lockModule = svnManager.GetModule<SVNLock>();
            if (lockModule == null)
            {
                LogToPanel($"<color={SVNColors.Warning}>[Refresh]</color> SVNLock module unavailable.");
                return;
            }

            // 1. JEDYNE 'svn status -u' w cyklu:
            List<SVNLockDetails> allLocks = await lockModule.GetDetailedLocks(svnManager.WorkingDir) ?? new List<SVNLockDetails>();

            if (!IsSessionActive(expectedVersion))
                return;

            // 2. Cache z TYCH SAMYCH danych (ReplaceAll + drzewo lock-flags):
            await lockModule.RefreshLockCacheAsync(true, preloadedLocks: allLocks);

            if (!IsSessionActive(expectedVersion))
                return;

            // 3. Tabela obcych locków:
            string me = (svnManager.CurrentUserName ?? "NULL").Trim();

            List<SVNLockDetails> othersLocks = allLocks.Where(l =>
                l != null &&
                !string.IsNullOrEmpty(l.Owner) &&
                !string.Equals(l.Owner.Trim(), me, StringComparison.OrdinalIgnoreCase)).ToList();

            if (othersLocks.Count > 0)
                Populate(othersLocks);

            // 4. Protection — TYLKO do podsumowania:
            string protectedPart = "protection: unavailable";
            SVNFileProtection protection = svnManager.GetModule<SVNFileProtection>();

            if (protection != null)
            {
                try
                {
                    var snapshot = await protection.GetProtectionSnapshotAsync().ConfigureAwait(false);
                    if (snapshot != null)
                    {
                        int total = snapshot.Count;
                        int locked = snapshot.Count(i => i != null && !string.IsNullOrWhiteSpace(i.LockOwner));

                        protectedPart = total == 0
                            ? "protection: none"
                            : locked > 0
                                ? $"protection: {total} ({locked} locked, {total - locked} free)"
                                : $"protection: {total} (all free)";
                    }
                }
                catch { /* podsumowanie bez protection — refresh NIE pada */ }
            }

            if (!IsSessionActive(expectedVersion))
                return;

            string locksPart =
                allLocks.Count == 0
                    ? "no locks"
                    : othersLocks.Count == 0
                        ? $"no foreign locks ({allLocks.Count} total)"
                        : $"{othersLocks.Count} foreign lock{(othersLocks.Count == 1 ? "" : "s")} ({allLocks.Count} total)";

            LogToPanel($"<color={SVNColors.StatusAdded}>[Refresh]</color> {locksPart} — {protectedPart}");

            // 6. Fingerprint + licznik PRZED eventem (własny event -> skip):
            _lastLocksFingerprint = ComputeFingerprint(othersLocks);
            _lastForeignLocksCount = othersLocks.Count;

            // 7. JEDYNY sygnał — ProtectedPanel odświeża się sam:
            svnManager.RaiseRepositoryStateChanged();
        }
        catch (OperationCanceledException)
        {
            // Anulowane w trakcie cyklu życia.
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                LogToPanel($"<color={SVNColors.Warning}>[Refresh]</color> Sync failed: {ex.Message}");
        }
        finally
        {
            isProcessing = false;
        }
    }

    private static string ComputeFingerprint(List<SVNLockDetails> locks)
    {
        if (locks == null || locks.Count == 0)
            return string.Empty;

        return string.Join("|", locks
            .Where(l => l != null)
            .OrderBy(l => l.Path, StringComparer.OrdinalIgnoreCase)
            .Select(l => $"{l.Path}|{l.Owner}"));
    }

    private void Populate(List<SVNLockDetails> locks)
    {
        if (!Application.isPlaying || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (lockEntryPrefab == null || locksContainer == null)
            return;

        foreach (SVNLockDetails lockItem in locks)
        {
            if (lockItem == null)
                continue;

            GameObject entry = Instantiate(lockEntryPrefab, locksContainer);
            LockUIItem uiItem = entry.GetComponent<LockUIItem>();

            if (uiItem != null)
            {
                SVNLockDetails captured = lockItem;
                uiItem.Setup(
                    captured.Path,
                    captured.Owner,
                    captured.CreationDate,
                    captured.Comment,
                    false,
                    () => _ = ExecuteLockActionAsync(captured, isSteal: true),
                    () => _ = ExecuteLockActionAsync(captured, isSteal: false),
                    stealLockConsole
                );
            }
        }
    }

    // ================= STEAL / BREAK — akcja + 1 pełny cykl =================

    private async Task ExecuteLockActionAsync(SVNLockDetails lockDetails, bool isSteal)
    {
        if (isProcessing || lockDetails == null || !Application.isPlaying || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!EnsureBound())
            return;

        int version = _sessionVersion;
        isProcessing = true;

        try
        {
            if (svnManager != null)
                await svnManager.CancelBackgroundTasksAsync();

            if (!IsSessionActive(version))
                return;

            string cmd;
            if (isSteal)
            {
                string safeUser = (svnManager.CurrentUserName ?? "Unknown").Replace("\"", "'");
                cmd = $"lock --force -m \"Administrative takeover by {safeUser}\" \"{lockDetails.FullPath}\"";
            }
            else
            {
                cmd = $"unlock --force \"{lockDetails.FullPath}\"";
            }

            await SvnRunner.RunAsync(cmd, svnManager.WorkingDir);

            if (!IsSessionActive(version))
                return;

            LogToPanel(isSteal
                ? $"<color={SVNColors.StatusAdded}>[Success]</color> Stole lock: {lockDetails.Path}"
                : $"<color={SVNColors.StatusAdded}>[Success]</color> Lock broken: {lockDetails.Path}");

            SVNStatus.ClearLockCache();
            SVNStatus statusModule = svnManager.GetModule<SVNStatus>();
            if (statusModule != null)
                await statusModule.RefreshAfterAction();
        }
        catch (OperationCanceledException)
        {
            // Anulowane.
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
            {
                string label = isSteal ? "Steal" : "Break";
                LogToPanel($"<color={SVNColors.Warning}>[Error]</color> {label} failed: {ex.Message}");
            }
        }
        finally
        {
            isProcessing = false;
        }

        if (IsSessionActive(version))
            _ = RefreshAllAsync(version);   // locks + cache + event -> protected
    }

    // ================= POMOCNICZE =================

    private bool EnsureBound()
    {
        if (svnUI == null)
            svnUI = SVNUI.Instance;

        if (svnManager == null)
            svnManager = SVNManager.Instance;

        return svnManager != null;
    }

    private void SubscribeEvents()
    {
        if (_eventsSubscribed || svnManager == null)
            return;

        svnManager.OnProjectChanged += OnProjectChangedHandler;
        svnManager.OnRepositoryStateChanged += OnRepositoryStateChangedHandler;
        _eventsSubscribed = true;
    }

    private void UnsubscribeEvents()
    {
        if (!_eventsSubscribed)
            return;

        if (svnManager != null)
        {
            try { svnManager.OnProjectChanged -= OnProjectChangedHandler; }
            catch { }

            try { svnManager.OnRepositoryStateChanged -= OnRepositoryStateChangedHandler; }
            catch { }
        }

        _eventsSubscribed = false;
    }

    private int BumpSessionVersion() => Interlocked.Increment(ref _sessionVersion);

    private bool IsSessionActive(int version)
    {
        return !_isDestroyed &&
               !SVNLogBridge.IsShuttingDown &&
               this != null &&
               gameObject.activeInHierarchy &&
               version == _sessionVersion;
    }

    private void CancelSwitchDelay()
    {
        if (_switchCts == null)
            return;

        try { _switchCts.Cancel(); }
        catch { }

        try { _switchCts.Dispose(); }
        catch { }

        _switchCts = null;
    }

    private void ClearContainer()
    {
        if (locksContainer == null)
            return;

        foreach (Transform child in locksContainer)
        {
            if (child != null)
                Destroy(child.gameObject);
        }
    }

    private void LogToPanel(string msg, bool append = true)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || stealLockConsole == null)
            return;

        if (append)
            stealLockConsole.text += msg + "\n";
        else
            stealLockConsole.text = msg + "\n";
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown || ex == null)
            return;

        try { SVNLogBridge.LogException(ex); }
        catch { }
    }
}
