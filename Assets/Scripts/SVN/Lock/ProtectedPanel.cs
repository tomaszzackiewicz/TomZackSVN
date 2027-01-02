using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using SVN.Core;

public class ProtectedPanel : MonoBehaviour
{
    public static ProtectedPanel Instance { get; private set; }

    [Header("Tabela — Content ScrollView + prefab wiersza")]
    [SerializeField] private Transform rowsContainer = null;
    [SerializeField] private GameObject rowPrefab = null;

    [Header("Stany UI (opcjonalne)")]
    [SerializeField] private GameObject placeholderRoot = null;
    [SerializeField] private TMP_Text placeholderLabel = null;
    [SerializeField] private TMP_Text countLabel = null;
    [SerializeField] private TMP_Text updatedLabel = null;

    [Header("Przyciski (opcjonalne)")]
    [SerializeField] private Button refreshButton = null;

    private SVNUI svnUI;
    private SVNManager svnManager;
    private SVNManager _subscribedManager;
    private bool _isDuplicate;

    private static readonly object _cacheLock = new object();
    private static List<SVNFileProtection.ProtectionInfo> _lastSnapshot;
    private static string _cacheRoot;
    private static DateTime _lastUpdateTimeUtc = DateTime.MinValue;

    private CancellationTokenSource _refreshCts;
    private readonly List<GameObject> _rowObjects = new List<GameObject>();
    private readonly List<ProtectedRowController> _rowControllers = new List<ProtectedRowController>();
    private int _projectGeneration;
    private int _refreshGeneration;
    private int _repoRefreshGeneration;
    private int _rowActionInFlight;
    private int _destroyed;
    private int _rebuildGeneration;

    // FIX: refresh w locie nie jest anulowany przez kolejny event.
    // Kolejne prosby lacza sie w jeden pending refresh po zakonczeniu biezacego.
    private readonly object _refreshStateLock = new object();
    private bool _refreshInFlight;
    private bool _refreshPending;
    private bool _pendingForceRebuild;
    private bool _pendingEnsureFreshLockCache;

    // FIX: debounce eventow repozytorium (z maksymalnym czasem oczekiwania).
    private readonly object _scheduleLock = new object();
    private DateTime _repoRefreshPendingSinceUtc = DateTime.MinValue;
    private const int RepoRefreshDebounceMs = 350;
    private const int RepoRefreshMaxWaitMs = 2000;

    // FIX: wiersze budowane partiami, z budzetem czasu na klatke.
    private const int RowsPerChunk = 16;
    private const float RebuildFrameBudgetSeconds = 0.004f;
    private string _displayedRoot;
    private int _snapshotCount;

    private string CurrentNormalizedRoot =>
        NormalizeRoot(svnManager?.WorkingDir);

    private bool HasValidCache
    {
        get
        {
            if (svnManager == null) return false;
            string currentRoot = CurrentNormalizedRoot;
            lock (_cacheLock)
            {
                return _lastSnapshot != null &&
                       !string.IsNullOrEmpty(_cacheRoot) &&
                       string.Equals(_cacheRoot, currentRoot, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

#if UNITY_EDITOR
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        lock (_cacheLock)
        {
            _lastSnapshot = null;
            _cacheRoot = null;
            _lastUpdateTimeUtc = DateTime.MinValue;
        }
    }
#endif

    // ================= LIFECYCLE =================

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            _isDuplicate = true;
            enabled = false;
            return;
        }
        Instance = this;
    }

    private void EnsureManagerSubscription()
    {
        svnUI = SVNUI.Instance;
        var manager = SVNManager.Instance;
        if (manager == null) return;

        if (_subscribedManager == manager)
        {
            svnManager = manager;
            return;
        }

        UnsubscribeManager();
        _subscribedManager = manager;
        svnManager = manager;
        manager.OnProjectChanged += OnProjectChangedHandler;
        manager.OnRepositoryStateChanged += OnRepositoryStateChangedHandler;
    }

    private void UnsubscribeManager()
    {
        if (_subscribedManager == null) return;
        _subscribedManager.OnProjectChanged -= OnProjectChangedHandler;
        _subscribedManager.OnRepositoryStateChanged -= OnRepositoryStateChangedHandler;
        _subscribedManager = null;
    }

    private static List<SVNFileProtection.ProtectionInfo> CloneSnapshot(
        List<SVNFileProtection.ProtectionInfo> snapshot)
    {
        if (snapshot == null) return null;
        return snapshot.Select(i => i == null ? null : new SVNFileProtection.ProtectionInfo
        {
            Path = i.Path,
            State = i.State,
            LockOwner = i.LockOwner,
            LockIsMine = i.LockIsMine
        }).ToList();
    }

    private void OnEnable()
    {
        if (_isDuplicate) return;
        Volatile.Write(ref _destroyed, 0);
        EnsureManagerSubscription();

        if (refreshButton != null)
        {
            refreshButton.onClick.RemoveListener(Button_Refresh);
            refreshButton.onClick.AddListener(Button_Refresh);
        }

        List<SVNFileProtection.ProtectionInfo> cachedSnapshot = null;
        if (HasValidCache)
        {
            lock (_cacheLock)
            {
                if (_lastSnapshot != null && _lastSnapshot.Count > 0)
                    cachedSnapshot = CloneSnapshot(_lastSnapshot);
            }
        }

        if (cachedSnapshot != null)
        {
            _displayedRoot = CurrentNormalizedRoot;
            RebuildRows(cachedSnapshot);
            HidePlaceholder();
            UpdateMetaLabels("cached");
        }
        else
        {
            ClearRows();
            ShowPlaceholder("Loading protected files…");
            UpdateMetaLabels();
        }

        _ = RefreshProtectedAsync(ensureFreshLockCache: cachedSnapshot == null);
    }

    private void OnDisable()
    {
        UnsubscribeManager();

        if (refreshButton != null)
            refreshButton.onClick.RemoveListener(Button_Refresh);

        CancelRefresh();
        Interlocked.Increment(ref _rebuildGeneration);
        Interlocked.Increment(ref _repoRefreshGeneration);
        lock (_scheduleLock) _repoRefreshPendingSinceUtc = DateTime.MinValue;
    }

    private void OnDestroy()
    {
        Volatile.Write(ref _destroyed, 1);
        UnsubscribeManager();
        if (refreshButton != null)
            refreshButton.onClick.RemoveListener(Button_Refresh);
        CancelRefresh();
        if (Instance == this)
            Instance = null;
    }

    // ================= ZMIANA PROJEKTU =================

    private void OnProjectChangedHandler(SVNProject project)
    {
        EnqueueOnMainThread(() =>
        {
            if (!IsAlive()) return;

            Interlocked.Increment(ref _projectGeneration);
            CancelRefresh();

            lock (_cacheLock)
            {
                _lastSnapshot = null;
                _cacheRoot = null;
                _lastUpdateTimeUtc = DateTime.MinValue;
            }

            _snapshotCount = 0;
            _displayedRoot = null;

            if (!isActiveAndEnabled) return;

            ClearRows();
            ShowPlaceholder("Loading protected files…");
            UpdateMetaLabels();

            int gen = Volatile.Read(ref _projectGeneration);
            CancellationToken token = ResetAndGetRefreshToken();
            _ = RefreshAfterProjectSwitchAsync(TimeSpan.FromSeconds(0.75), gen, token);
        });
    }

    private async Task RefreshAfterProjectSwitchAsync(TimeSpan delay, int myGeneration, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        EnqueueOnMainThread(() =>
        {
            if (!IsAlive() || !isActiveAndEnabled || token.IsCancellationRequested) return;
            if (myGeneration != Volatile.Read(ref _projectGeneration)) return;
            _ = RefreshProtectedAsync(ensureFreshLockCache: true);
        });
    }

    private void OnRepositoryStateChangedHandler() => ScheduleRefreshCoalesced();

    private void ScheduleRefreshCoalesced()
    {
        int gen = Interlocked.Increment(ref _repoRefreshGeneration);

        int delayMs;
        lock (_scheduleLock)
        {
            DateTime now = DateTime.UtcNow;
            if (_repoRefreshPendingSinceUtc == DateTime.MinValue)
                _repoRefreshPendingSinceUtc = now;

            double waitedMs = (now - _repoRefreshPendingSinceUtc).TotalMilliseconds;
            delayMs = waitedMs >= RepoRefreshMaxWaitMs ? 0 : RepoRefreshDebounceMs;
            if (delayMs == 0)
                _repoRefreshPendingSinceUtc = DateTime.MinValue;
        }

        _ = DebouncedRefreshAsync(gen, delayMs);
    }

    private async Task DebouncedRefreshAsync(int gen, int delayMs)
    {
        if (delayMs > 0)
        {
            try { await Task.Delay(delayMs).ConfigureAwait(false); }
            catch { return; }
        }

        EnqueueOnMainThread(() =>
        {
            if (gen != Volatile.Read(ref _repoRefreshGeneration)) return;
            if (!IsAlive() || !isActiveAndEnabled) return;

            lock (_scheduleLock) _repoRefreshPendingSinceUtc = DateTime.MinValue;
            EnsureManagerSubscription();
            _ = RefreshProtectedAsync();
        });
    }

    // ================= PUBLIC API =================

    public void Button_Refresh()
    {
        if (_isDuplicate) return;
        Interlocked.Increment(ref _repoRefreshGeneration);
        lock (_scheduleLock) _repoRefreshPendingSinceUtc = DateTime.MinValue;
        EnsureManagerSubscription();
        _ = RefreshProtectedAsync(forceRebuild: true, ensureFreshLockCache: true);
    }

    public void NotifyProtectionChanged() => ScheduleRefreshCoalesced();

    // ================= REFRESH =================

    private CancellationToken ResetAndGetRefreshToken()
    {
        SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));
        var newCts = new CancellationTokenSource();
        Interlocked.Exchange(ref _refreshCts, newCts);
        return newCts.Token;
    }

    private async Task RefreshProtectedAsync(bool forceRebuild = false, bool ensureFreshLockCache = false)
    {
        lock (_refreshStateLock)
        {
            if (_refreshInFlight)
            {
                _refreshPending = true;
                _pendingForceRebuild |= forceRebuild;
                _pendingEnsureFreshLockCache |= ensureFreshLockCache;
                return;
            }
            _refreshInFlight = true;
        }

        bool currentForceRebuild = forceRebuild;
        bool currentEnsureFresh = ensureFreshLockCache;

        while (true)
        {
            try
            {
                await RefreshProtectedCoreAsync(currentForceRebuild, currentEnsureFresh)
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ProtectedPanel] Refresh wrapper failed: {ex.Message}");
            }

            lock (_refreshStateLock)
            {
                if (!_refreshPending)
                {
                    _refreshInFlight = false;
                    return;
                }

                currentForceRebuild = _pendingForceRebuild;
                currentEnsureFresh = _pendingEnsureFreshLockCache;
                _refreshPending = false;
                _pendingForceRebuild = false;
                _pendingEnsureFreshLockCache = false;
            }
        }
    }

    private async Task RefreshProtectedCoreAsync(bool forceRebuild = false, bool ensureFreshLockCache = false)
    {
        if (!IsAlive() || !isActiveAndEnabled || _isDuplicate) return;

        EnsureManagerSubscription();
        var manager = svnManager ?? SVNManager.Instance;
        svnManager = manager;
        svnUI = SVNUI.Instance;
        int myRefreshGeneration = Interlocked.Increment(ref _refreshGeneration);

        if (manager == null)
        {
            ShowPlaceholder("SVNManager not ready — reopen the panel.", isError: true);
            return;
        }

        var protection = manager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            ShowPlaceholder("SVNFileProtection module unavailable.", isError: true);
            return;
        }

        int myGeneration = Volatile.Read(ref _projectGeneration);
        string myRoot = NormalizeRoot(manager.WorkingDir);
        if (string.IsNullOrEmpty(myRoot))
        {
            ClearRows();
            ShowPlaceholder("No project selected.");
            UpdateMetaLabels();
            return;
        }

        SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _refreshCts, cts);
        CancellationToken token = cts.Token;

        if (_rowObjects.Count == 0)
            ShowPlaceholder("Loading protected files…");

        try
        {
            if (ensureFreshLockCache)
            {
                var lockModule = manager.GetModule<SVNLock>();
                if (lockModule != null)
                {
                    try
                    {
                        // Bez timeoutu: czekamy do konca albo do anulowania
                        // (zmiana projektu / zamkniecie panelu).
                        await lockModule.RefreshLockCacheAsync(true, token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* nie przerywamy — snapshot może być starszy */ }

                    token.ThrowIfCancellationRequested();
                }
            }

            List<SVNFileProtection.ProtectionInfo> snapshot =
                await protection.GetProtectionSnapshotAsync(token)
                    .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (snapshot == null)
                throw new InvalidOperationException("Protection snapshot is NULL.");

            List<SVNFileProtection.ProtectionInfo> ordered = snapshot
                .Where(i => i != null && !string.IsNullOrWhiteSpace(i.Path))
                .GroupBy(i => NormalizeRelPath(i.Path), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(i => i.Path ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (myGeneration != Volatile.Read(ref _projectGeneration))
                return;

            string currentRoot = NormalizeRoot(manager.WorkingDir);
            if (!string.Equals(myRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
                return;

            bool contentChanged;
            lock (_cacheLock)
            {
                contentChanged = !SnapshotsEqual(_lastSnapshot, ordered);
                _lastSnapshot = CloneSnapshot(ordered);
                _lastUpdateTimeUtc = DateTime.UtcNow;
                _cacheRoot = myRoot;
            }

            EnqueueOnMainThread(() =>
            {
                if (!IsAlive() || !isActiveAndEnabled) return;
                if (myRefreshGeneration != Volatile.Read(ref _refreshGeneration)) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                _snapshotCount = ordered.Count;
                _displayedRoot = myRoot;
                HidePlaceholder();

                if (ordered.Count == 0)
                {
                    ClearRows();
                    _snapshotCount = 0;
                    ShowPlaceholder("No protected files.");
                    UpdateMetaLabels(forceRebuild ? "refreshed" : null);
                    return;
                }

                bool rowsMismatch = _rowObjects.Count != ordered.Count ||
                                    _rowObjects.Any(go => go == null);
                if (contentChanged || forceRebuild || rowsMismatch)
                    RebuildRows(ordered);

                UpdateMetaLabels(forceRebuild ? "refreshed" : null);
            });
        }
        catch (OperationCanceledException)
        {
            // cancelled
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] Refresh failed: {ex.Message}");

            EnqueueOnMainThread(() =>
            {
                if (!IsAlive() || !isActiveAndEnabled) return;
                if (myRefreshGeneration != Volatile.Read(ref _refreshGeneration)) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                if (_rowObjects.Count == 0)
                    ShowPlaceholder("Refresh failed — click Refresh to retry.", isError: true);
                else
                {
                    HidePlaceholder();
                    UpdateMetaLabels("refresh failed — showing cache");
                }
            });
        }
        finally
        {
            // FIX: nie anulujemy CTS w finally. Kolejkowana akcja UI sprawdzala
            // token.IsCancellationRequested i po ConfigureAwait(false) zawsze
            // widziala anulowanie z finally, wiec UI sie nie odswiezalo.
            if (Interlocked.CompareExchange(ref _refreshCts, null, cts) == cts)
                _ = DisposeLaterAsync(cts);
        }
    }

    private void CancelRefresh()
    {
        lock (_refreshStateLock)
        {
            _refreshPending = false;
            _pendingForceRebuild = false;
            _pendingEnsureFreshLockCache = false;
        }
        Interlocked.Increment(ref _refreshGeneration);
        SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));
    }

    private static async Task DisposeLaterAsync(CancellationTokenSource cts)
    {
        try { await Task.Delay(5000).ConfigureAwait(false); } catch { }
        try { cts.Dispose(); } catch { }
    }

    // ================= BUILD =================

    private void RebuildRows(List<SVNFileProtection.ProtectionInfo> snapshot)
    {
        int gen = Interlocked.Increment(ref _rebuildGeneration);
        _ = RebuildRowsAsync(snapshot, gen);
    }

    // FIX: wiersze budowane partiami (RowsPerChunk + budzet czasu na klatke),
    // zamiast Instantiate/SetActive/Setup dla wszystkich w jednej klatce.
    // Nowszy RebuildRows albo ClearRows uniewaznia biezace budowanie przez gen.
    private async Task RebuildRowsAsync(
        List<SVNFileProtection.ProtectionInfo> snapshot, int gen)
    {
        try
        {
            var items = new List<SVNFileProtection.ProtectionInfo>();
            if (snapshot != null)
            {
                foreach (var info in snapshot)
                    if (info != null) items.Add(info);
            }

            _snapshotCount = items.Count;
            _displayedRoot = CurrentNormalizedRoot;

            if (rowsContainer == null || rowPrefab == null)
            {
                Debug.LogError("[ProtectedPanel] rowsContainer / rowPrefab NOT ASSIGNED. Assign in Inspector.");
                ShowPlaceholder("Row prefab/container not assigned.", isError: true);
                return;
            }

            // Nadmiarowe wiersze chowamy od razu, niszczymy partiami na koncu.
            var excessToDestroy = new List<GameObject>();
            for (int i = _rowObjects.Count - 1; i >= items.Count; i--)
            {
                var go = _rowObjects[i];
                _rowObjects.RemoveAt(i);
                _rowControllers.RemoveAt(i);
                if (go == null) continue;
                if (go.activeSelf) go.SetActive(false);
                excessToDestroy.Add(go);
            }

            int built = 0;
            int builtInChunk = 0;
            float chunkStartTime = Time.realtimeSinceStartup;

            // Kontener wylaczamy tylko przy malej liczbie wierszy (jedna partia).
            // Przy duzej liscie wiersze maja sie pojawiac stopniowo.
            bool containerWasActive = rowsContainer.gameObject.activeSelf;
            bool deactivateContainer = containerWasActive && items.Count <= RowsPerChunk;
            if (deactivateContainer) rowsContainer.gameObject.SetActive(false);

            bool completed = false;
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (gen != Volatile.Read(ref _rebuildGeneration) ||
                        !IsAlive() || !isActiveAndEnabled)
                        break;

                    var info = items[i];

                    GameObject rowObject = i < _rowObjects.Count ? _rowObjects[i] : null;
                    if (rowObject == null)
                    {
                        try { rowObject = Instantiate(rowPrefab, rowsContainer); }
                        catch (Exception ex)
                        {
                            Debug.LogError($"[ProtectedPanel] Instantiate: {ex.Message}");
                            continue;
                        }
                        if (rowObject == null) continue;

                        if (i < _rowObjects.Count)
                        {
                            _rowObjects[i] = rowObject;
                            _rowControllers[i] = null;
                        }
                        else
                        {
                            _rowObjects.Add(rowObject);
                            _rowControllers.Add(null);
                        }
                    }

                    if (!rowObject.activeSelf)
                        rowObject.SetActive(true);
                    if (rowObject.transform.GetSiblingIndex() != i)
                        rowObject.transform.SetSiblingIndex(i);

                    try
                    {
                        SetupRow(rowObject, info, i);
                        built++;
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[ProtectedPanel] SetupRow failed: {ex.Message}");
                    }

                    builtInChunk++;
                    bool chunkFull = builtInChunk >= RowsPerChunk;
                    bool budgetExceeded =
                        Time.realtimeSinceStartup - chunkStartTime > RebuildFrameBudgetSeconds;

                    if ((chunkFull || budgetExceeded) && i + 1 < items.Count)
                    {
                        if (built > 0) HidePlaceholder();
                        await Task.Yield();
                        builtInChunk = 0;
                        chunkStartTime = Time.realtimeSinceStartup;
                    }
                }

                completed = gen == Volatile.Read(ref _rebuildGeneration);

                // Nadmiar niszczymy zawsze, takze po przerwaniu budowania,
                // bo te obiekty nie sa juz na liscie _rowObjects.
                int destroyedInChunk = 0;
                foreach (var go in excessToDestroy)
                {
                    if (!IsAlive()) break;
                    if (go == null) continue;
                    if (Application.isPlaying) Destroy(go);
                    else DestroyImmediate(go);

                    destroyedInChunk++;
                    if (destroyedInChunk >= RowsPerChunk)
                    {
                        await Task.Yield();
                        destroyedInChunk = 0;
                    }
                }
            }
            finally
            {
                // Zawsze wlaczamy kontener z powrotem, takze gdy budowanie
                // zostalo zastapione nowszym albo przerwane przez ClearRows.
                if (deactivateContainer && rowsContainer != null)
                    rowsContainer.gameObject.SetActive(true);
            }

            if (built > 0 && completed)
                HidePlaceholder();
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] RebuildRows failed: {ex.Message}");
        }
    }

    private void SetupRow(GameObject rowObject, SVNFileProtection.ProtectionInfo info, int index)
    {
        if (rowObject == null || info == null) return;

        var row = index >= 0 && index < _rowControllers.Count ? _rowControllers[index] : null;
        if (row == null)
        {
            row = rowObject.GetComponent<ProtectedRowController>()
                  ?? rowObject.GetComponentInChildren<ProtectedRowController>(true);
            if (index >= 0 && index < _rowControllers.Count)
                _rowControllers[index] = row;
        }

        if (row != null)
        {
            row.Setup(
                info,
                OnRowUnlock,
                OnRowLock,
                OnRowUnprotect,
                OnRowRevert,
                GetRowLogArea());
            return;
        }

        var text = rowObject.GetComponentInChildren<TMP_Text>(true);
        if (text != null)
        {
            text.text = BuildFallbackRowText(info);
        }
        else
        {
            Debug.LogWarning(
                "[ProtectedPanel] Prefab has no ProtectedRowController AND no TMP_Text — row will be empty.");
        }
    }

    private TMP_Text GetRowLogArea()
    {
        if (svnUI != null && svnUI.LockDisplayArea != null)
            return svnUI.LockDisplayArea;
        return updatedLabel;
    }

    private static string BuildFallbackRowText(SVNFileProtection.ProtectionInfo info)
    {
        string owner = string.IsNullOrWhiteSpace(info.LockOwner) ? "—" : EscapeForTMP(info.LockOwner);
        return $"{EscapeForTMP(info.Path)}   [{info.State}]   lock: {owner}";
    }

    private void ClearRows()
    {
        Interlocked.Increment(ref _rebuildGeneration);
        var toDestroy = new List<GameObject>(_rowObjects);
        _rowObjects.Clear();
        _rowControllers.Clear();
        _snapshotCount = 0;
        _displayedRoot = null;

        foreach (var go in toDestroy)
            if (go != null && go.activeSelf) go.SetActive(false);

        // FIX: Destroy wszystkich wierszy w jednej akcji potrafil
        // przekroczyc budzet klatki przy dluzszej liscie.
        _ = DestroyRowsChunkedAsync(toDestroy);
    }

    private async Task DestroyRowsChunkedAsync(List<GameObject> rows)
    {
        int destroyedInChunk = 0;
        foreach (var go in rows)
        {
            if (Volatile.Read(ref _destroyed) == 1) return;
            if (go == null) continue;
            if (Application.isPlaying) Destroy(go);
            else DestroyImmediate(go);

            destroyedInChunk++;
            if (destroyedInChunk >= RowsPerChunk)
            {
                await Task.Yield();
                destroyedInChunk = 0;
            }
        }
    }

    // ================= HANDLERY WIERSZY =================

    private bool TryEnterRowAction()
    {
        if (Interlocked.CompareExchange(ref _rowActionInFlight, 1, 0) == 0) return true;
        LogRow("<color=#FFAA00>[ProtectedPanel]</color> Another row action is already in progress.");
        return false;
    }
    private void ExitRowAction() => Interlocked.Exchange(ref _rowActionInFlight, 0);

    private bool ValidateRowAction(
        string path,
        out string abs,
        out SVNFileProtection.ProtectionInfo info)
    {
        abs = null;
        info = FindInfoByPath(path);
        if (info == null)
        {
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Row is stale — refresh the panel.");
            return false;
        }

        if (!string.Equals(_displayedRoot, CurrentNormalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Project changed — refresh the panel.");
            _ = RefreshProtectedAsync(ensureFreshLockCache: true);
            return false;
        }

        string rel = NormalizeRelPath(path);
        if (rel.Length == 0 || rel.Split('/').Contains(".."))
        {
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Invalid row path.");
            return false;
        }

        abs = MakeRowPathAbsolute(path);
        string root = NormalizeRoot(_displayedRoot);
        if (string.IsNullOrEmpty(abs) ||
            !abs.Replace('\\', '/').StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
        {
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Row path is outside the working copy.");
            return false;
        }

        return true;
    }

    private async Task RefreshAfterRowActionAsync()
    {
        if (!IsAlive() || !isActiveAndEnabled) return;
        try { await RefreshProtectedAsync(ensureFreshLockCache: false).ConfigureAwait(true); }
        catch (Exception ex) { Debug.LogWarning($"[ProtectedPanel] Refresh after row action: {ex.Message}"); }
    }

    // Block 1: ProtectedPanel.cs -> OnRowLock
    private async Task OnRowLock(string path, string lockOwner)
    {
        if (!TryEnterRowAction()) return;
        var lockModule = svnManager?.GetModule<SVNLock>();
        if (lockModule == null) { ExitRowAction(); return; }

        bool ok = false;
        try
        {
            if (!ValidateRowAction(path, out string abs, out var info)) return;
            if (info.State != SVNFileProtection.ProtectionState.Protected ||
                (!string.IsNullOrWhiteSpace(info.LockOwner) && !info.LockIsMine))
            {
                LogRow("<color=#FFAA00>[ProtectedPanel]</color> Lock not available for this row state.");
                return;
            }

            ok = await lockModule.LockSingleFileAsync(abs).ConfigureAwait(true);

            if (!ok)
                LogRow("<color=#FFAA00>[ProtectedPanel]</color> Lock not executed (busy/error).");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] Lock failed: {ex.Message}");
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Lock failed.");
        }
        finally
        {
            ExitRowAction();
            if (ok) await RefreshAfterRowActionAsync().ConfigureAwait(true);
        }
    }

    // Block 2: ProtectedPanel.cs -> OnRowUnlock
    private async Task OnRowUnlock(string path, string lockOwner)
    {
        if (!TryEnterRowAction()) return;
        var lockModule = svnManager?.GetModule<SVNLock>();
        if (lockModule == null) { ExitRowAction(); return; }

        bool ok = false;
        try
        {
            if (!ValidateRowAction(path, out string abs, out var info)) return;
            if (!info.LockIsMine)
            {
                LogRow("<color=#FFAA00>[ProtectedPanel]</color> Unlock not available — lock is not yours.");
                return;
            }

            ok = await lockModule.UnlockSingleFileAsync(abs).ConfigureAwait(true);

            if (!ok)
                LogRow("<color=#FFAA00>[ProtectedPanel]</color> Unlock not executed (busy/error).");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] Unlock failed: {ex.Message}");
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Unlock failed.");
        }
        finally
        {
            ExitRowAction();
            if (ok) await RefreshAfterRowActionAsync().ConfigureAwait(true);
        }
    }

    // Block 3: ProtectedPanel.cs -> OnRowUnprotect
    private async Task OnRowUnprotect(string path, string lockOwner)
    {
        if (!TryEnterRowAction()) return;
        var protection = svnManager?.GetModule<SVNFileProtection>();
        if (protection == null) { ExitRowAction(); return; }

        bool completed = false;

        try
        {
            if (!ValidateRowAction(path, out string abs, out var info)) return;
            if (!string.IsNullOrWhiteSpace(info.LockOwner) && !info.LockIsMine)
            {
                LogRow("<color=#FFAA00>[ProtectedPanel]</color> Blocked by a foreign lock.");
                return;
            }

            if (info.State == SVNFileProtection.ProtectionState.PendingAdd)
            {
                LogRow("<color=#00E5FF>[ProtectedPanel]</color> Publish (retry).");
                await protection.ProtectFiles(new List<string> { abs }).ConfigureAwait(true);
            }
            else
            {
                await protection.UnprotectFiles(new List<string> { abs }).ConfigureAwait(true);
            }
            completed = true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] Unprotect/publish failed: {ex.Message}");
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Operation failed.");
        }
        finally
        {
            ExitRowAction();
            if (completed) await RefreshAfterRowActionAsync().ConfigureAwait(true);
        }
    }

    // Block 4: ProtectedPanel.cs -> OnRowRevert
    private async Task OnRowRevert(string path, string lockOwner)
    {
        if (!TryEnterRowAction()) return;
        var protection = svnManager?.GetModule<SVNFileProtection>();
        if (protection == null) { ExitRowAction(); return; }

        bool completed = false;
        try
        {
            if (!ValidateRowAction(path, out string abs, out var info)) return;
            if (info.State == SVNFileProtection.ProtectionState.Protected)
            {
                LogRow("<color=#FFAA00>[ProtectedPanel]</color> Nothing to revert for this row.");
                return;
            }

            await protection.RevertProtectionChangeAsync(abs).ConfigureAwait(true);
            completed = true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] Revert failed: {ex.Message}");
            LogRow("<color=#FFAA00>[ProtectedPanel]</color> Revert failed.");
        }
        finally
        {
            ExitRowAction();
            if (completed) await RefreshAfterRowActionAsync().ConfigureAwait(true);
        }
    }

    private SVNFileProtection.ProtectionInfo FindInfoByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string target = NormalizeRelPath(path);

        lock (_cacheLock)
        {
            if (_lastSnapshot == null) return null;

            foreach (var i in _lastSnapshot)
            {
                if (i == null || string.IsNullOrWhiteSpace(i.Path)) continue;
                if (string.Equals(NormalizeRelPath(i.Path), target, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        return null;
    }

    private string MakeRowPathAbsolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;

        string p = path.Replace('\\', '/').Trim();
        if (Path.IsPathRooted(p) || p.StartsWith("//", StringComparison.Ordinal))
            return p;

        string root = NormalizeRoot(_displayedRoot);
        if (string.IsNullOrEmpty(root))
        {
            string cachedRoot;
            lock (_cacheLock)
                cachedRoot = _cacheRoot;
            root = NormalizeRoot(cachedRoot);
        }
        if (string.IsNullOrEmpty(root))
            root = CurrentNormalizedRoot;

        if (string.IsNullOrEmpty(root)) return p;
        return root + "/" + NormalizeRelPath(p);
    }

    private void LogRow(string message)
    {
        EnqueueOnMainThread(() =>
        {
            if (!IsAlive()) return;
            if (svnUI?.LockDisplayArea != null)
                SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, message, append: true);
            else
                SVNLogBridge.LogLine(message, true);
        });
    }

    // ================= PLACEHOLDER + META =================

    private void ShowPlaceholder(string message, bool isError = false)
    {
        GameObject root = placeholderRoot != null
            ? placeholderRoot
            : (placeholderLabel != null ? placeholderLabel.gameObject : null);

        if (root != null) root.SetActive(true);

        if (placeholderLabel != null)
        {
            placeholderLabel.text = message;
            placeholderLabel.color = isError
                ? new Color(1f, 0.45f, 0.25f)
                : new Color(0.72f, 0.72f, 0.72f);
        }
    }

    private void HidePlaceholder()
    {
        if (placeholderRoot != null)
            placeholderRoot.SetActive(false);
        else if (placeholderLabel != null)
            placeholderLabel.gameObject.SetActive(false);
    }

    private void UpdateMetaLabels(string note = null)
    {
        if (countLabel != null)
            countLabel.text = $"{_snapshotCount} protected";

        if (updatedLabel != null)
        {
            DateTime lastUtc;
            lock (_cacheLock)
                lastUtc = _lastUpdateTimeUtc;

            string when = lastUtc == DateTime.MinValue
                ? "—"
                : lastUtc.ToLocalTime().ToString("HH:mm:ss");

            updatedLabel.text = string.IsNullOrEmpty(note)
                ? $"Updated: {when}"
                : $"Updated: {when} — {EscapeForTMP(note)}";
        }
    }

    // ================= POMOCNICZE =================

    private bool IsAlive() => Volatile.Read(ref _destroyed) == 0 && !SVNLogBridge.IsShuttingDown;

    private static string NormalizeRoot(string path) =>
        (path ?? "").Trim().Trim('"', '\'').Replace('\\', '/').Trim().TrimEnd('/');

    private static string NormalizeRelPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var segments = new List<string>();
        foreach (string segment in path.Replace('\\', '/').Split('/'))
        {
            if (string.IsNullOrEmpty(segment) || segment == ".") continue;
            segments.Add(segment);
        }
        return string.Join("/", segments);
    }

    private static string EscapeForTMP(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
        return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
    }

    private void EnqueueOnMainThread(Action action)
    {
        if (action == null || !IsAlive()) return;

        // FIX: bez synchronicznego wykonania na main threadzie,
        // akcja ma isc przez budzet dispatchera jak kazda inna.
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (!IsAlive()) return;
            try { action(); }
            catch (Exception ex) { Debug.LogWarning($"[ProtectedPanel] Main-thread action: {ex.Message}"); }
        });
    }

    private static bool SnapshotsEqual(
        List<SVNFileProtection.ProtectionInfo> a,
        List<SVNFileProtection.ProtectionInfo> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        if (a.Count != b.Count) return false;

        for (int i = 0; i < a.Count; i++)
        {
            var x = a[i];
            var y = b[i];

            if (x == null || y == null)
            {
                if (!ReferenceEquals(x, y)) return false;
                continue;
            }

            if (!string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase)) return false;
            if (x.State != y.State) return false;
            if (!string.Equals(x.LockOwner ?? "", y.LockOwner ?? "", StringComparison.Ordinal)) return false;
            if (x.LockIsMine != y.LockIsMine) return false;
        }

        return true;
    }
}
