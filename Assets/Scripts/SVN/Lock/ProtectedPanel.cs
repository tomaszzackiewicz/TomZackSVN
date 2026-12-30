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

    private static readonly object _cacheLock = new object();
    private static List<SVNFileProtection.ProtectionInfo> _lastSnapshot;
    private static string _cacheRoot;
    private static DateTime _lastUpdateTimeUtc = DateTime.MinValue;

    private CancellationTokenSource _refreshCts;
    private readonly List<GameObject> _rowObjects = new List<GameObject>();
    private int _projectGeneration;
    private int _rowActionInFlight;
    private int _destroyed;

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
        Instance = this;
    }

    private void OnEnable()
    {
        Volatile.Write(ref _destroyed, 0);
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;

        if (refreshButton != null)
        {
            refreshButton.onClick.RemoveListener(Button_Refresh);
            refreshButton.onClick.AddListener(Button_Refresh);
        }

        if (svnManager != null)
        {
            svnManager.OnProjectChanged -= OnProjectChangedHandler;
            svnManager.OnRepositoryStateChanged -= OnRepositoryStateChangedHandler;
            svnManager.OnProjectChanged += OnProjectChangedHandler;
            svnManager.OnRepositoryStateChanged += OnRepositoryStateChangedHandler;
        }

        List<SVNFileProtection.ProtectionInfo> cachedSnapshot = null;
        if (HasValidCache)
        {
            lock (_cacheLock)
            {
                if (_lastSnapshot != null && _lastSnapshot.Count > 0)
                    cachedSnapshot = _lastSnapshot.ToList();
            }
        }

        if (cachedSnapshot != null)
        {
            RebuildRows(cachedSnapshot);
            UpdateMetaLabels("cached");
        }
        else
        {
            ClearRows();
            ShowPlaceholder("Loading protected files…");
            UpdateMetaLabels();
        }

        _ = RefreshProtectedAsync(ensureFreshLockCache: true);
    }

    private void OnDisable()
    {
        if (svnManager != null)
        {
            svnManager.OnProjectChanged -= OnProjectChangedHandler;
            svnManager.OnRepositoryStateChanged -= OnRepositoryStateChangedHandler;
        }

        if (refreshButton != null)
            refreshButton.onClick.RemoveListener(Button_Refresh);

        CancelRefresh();
    }

    private void OnDestroy()
    {
        Volatile.Write(ref _destroyed, 1);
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

    private void OnRepositoryStateChangedHandler()
    {
        EnqueueOnMainThread(() =>
        {
            if (!IsAlive() || !isActiveAndEnabled) return;
            _ = RefreshProtectedAsync();
        });
    }

    // ================= PUBLIC API =================

    public void Button_Refresh()
        => _ = RefreshProtectedAsync(forceRebuild: true, ensureFreshLockCache: true);

    public void NotifyProtectionChanged()
    {
        EnqueueOnMainThread(() =>
        {
            if (!IsAlive() || !isActiveAndEnabled) return;
            _ = RefreshProtectedAsync();
        });
    }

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
        if (!IsAlive() || !isActiveAndEnabled) return;

        var manager = svnManager ?? SVNManager.Instance;
        svnManager = manager;
        svnUI = SVNUI.Instance;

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
                        await lockModule.RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* nie przerywamy — snapshot może być starszy */ }

                    token.ThrowIfCancellationRequested();
                }
            }

            List<SVNFileProtection.ProtectionInfo> snapshot =
                await FetchSnapshotWithTimeoutAsync(protection, TimeSpan.FromSeconds(30), token)
                    .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (snapshot == null)
                throw new InvalidOperationException("Protection snapshot is NULL.");

            List<SVNFileProtection.ProtectionInfo> ordered = snapshot
                .Where(i => i != null)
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
                _lastSnapshot = ordered;
                _lastUpdateTimeUtc = DateTime.UtcNow;
                _cacheRoot = myRoot;
            }

            EnqueueOnMainThread(() =>
            {
                if (!IsAlive() || !isActiveAndEnabled || token.IsCancellationRequested) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                HidePlaceholder();

                if (ordered.Count == 0)
                {
                    ClearRows();
                    ShowPlaceholder("No protected files.");
                    UpdateMetaLabels(forceRebuild ? "refreshed" : null);
                    return;
                }

                if (contentChanged || forceRebuild || _rowObjects.Count == 0)
                    RebuildRows(ordered);

                UpdateMetaLabels(forceRebuild ? "refreshed" : null);
            });
        }
        catch (OperationCanceledException)
        {
            // cancelled
        }
        catch (TimeoutException)
        {
            EnqueueOnMainThread(() =>
            {
                if (!IsAlive() || !isActiveAndEnabled || token.IsCancellationRequested) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                if (_rowObjects.Count == 0)
                    ShowPlaceholder("Refresh timed out — click Refresh to retry.", isError: true);
                else
                    UpdateMetaLabels("refresh timed out — showing cache");
            });
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[ProtectedPanel] Refresh failed: {ex.Message}");

            EnqueueOnMainThread(() =>
            {
                if (!IsAlive() || !isActiveAndEnabled || token.IsCancellationRequested) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                if (_rowObjects.Count == 0)
                    ShowPlaceholder("Refresh failed — click Refresh to retry.", isError: true);
                else
                    UpdateMetaLabels("refresh failed — showing cache");
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref _refreshCts, null, cts);
            SVNShared.CancelAndDisposeLater(cts);
        }
    }

    private void CancelRefresh()
    {
        SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));
    }

    private static async Task<List<SVNFileProtection.ProtectionInfo>> FetchSnapshotWithTimeoutAsync(
        SVNFileProtection protection,
        TimeSpan timeout,
        CancellationToken outerToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken, timeoutCts.Token);

        try
        {
            return await protection.GetProtectionSnapshotAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !outerToken.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    // ================= BUILD =================

    private void RebuildRows(List<SVNFileProtection.ProtectionInfo> snapshot)
    {
        ClearRows();

        if (rowsContainer == null || rowPrefab == null)
        {
            Debug.LogError("[ProtectedPanel] rowsContainer / rowPrefab NOT ASSIGNED. Assign in Inspector.");
            ShowPlaceholder("Row prefab/container not assigned.", isError: true);
            return;
        }

        if (snapshot == null)
        {
            Debug.LogWarning("[ProtectedPanel] RebuildRows(null).");
            return;
        }

        int built = 0;

        foreach (var info in snapshot)
        {
            if (info == null) continue;

            GameObject rowObject;
            try { rowObject = Instantiate(rowPrefab, rowsContainer); }
            catch (Exception ex) { Debug.LogError($"[ProtectedPanel] Instantiate: {ex}"); continue; }

            if (rowObject == null) continue;

            if (!rowObject.activeSelf)
                rowObject.SetActive(true);

            _rowObjects.Add(rowObject);

            try
            {
                SetupRow(rowObject, info);
                built++;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ProtectedPanel] SetupRow failed for '{info.Path}': {ex}");
            }
        }

        Debug.Log($"[ProtectedPanel] Built {built}/{snapshot.Count} row(s).");
    }

    private void SetupRow(GameObject rowObject, SVNFileProtection.ProtectionInfo info)
    {
        if (rowObject == null || info == null) return;

        var row = rowObject.GetComponent<ProtectedRowController>()
                  ?? rowObject.GetComponentInChildren<ProtectedRowController>(true);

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
                $"[ProtectedPanel] Prefab has no ProtectedRowController AND no TMP_Text — " +
                $"row for '{info.Path}' will be empty.");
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
        for (int i = 0; i < _rowObjects.Count; i++)
        {
            var go = _rowObjects[i];
            if (go == null) continue;
            if (go.activeSelf) go.SetActive(false);
            if (Application.isPlaying) Destroy(go);
            else DestroyImmediate(go);
        }
        _rowObjects.Clear();
    }

    // ================= HANDLERY WIERSZY =================

    private bool TryEnterRowAction() => Interlocked.CompareExchange(ref _rowActionInFlight, 1, 0) == 0;
    private void ExitRowAction() => Interlocked.Exchange(ref _rowActionInFlight, 0);

    // Block 1: ProtectedPanel.cs -> OnRowLock
    private async Task OnRowLock(string path, string lockOwner)
    {
        if (!TryEnterRowAction()) return;
        var lockModule = svnManager?.GetModule<SVNLock>();
        if (lockModule == null) { ExitRowAction(); return; }

        bool ok = false;
        try
        {
            ok = await lockModule
                .LockSingleFileAsync(MakeRowPathAbsolute(path))
                .ConfigureAwait(true);

            if (!ok)
                LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Lock not executed (busy/error): {EscapeForTMP(path)}");
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Lock failed: {EscapeForTMP(ex.Message)}");
        }
        finally
        {
            ExitRowAction();
            if (ok && IsAlive() && isActiveAndEnabled)
                await RefreshProtectedAsync(ensureFreshLockCache: false).ConfigureAwait(true);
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
            ok = await lockModule
                .UnlockSingleFileAsync(MakeRowPathAbsolute(path))
                .ConfigureAwait(true);

            if (!ok)
                LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Unlock not executed (busy/error): {EscapeForTMP(path)}");
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Unlock failed: {EscapeForTMP(ex.Message)}");
        }
        finally
        {
            ExitRowAction();
            if (ok && IsAlive() && isActiveAndEnabled)
                await RefreshProtectedAsync(ensureFreshLockCache: false).ConfigureAwait(true);
        }
    }

    // Block 3: ProtectedPanel.cs -> OnRowUnprotect
    private async Task OnRowUnprotect(string path, string lockOwner)
    {
        if (!TryEnterRowAction()) return;
        var protection = svnManager?.GetModule<SVNFileProtection>();
        if (protection == null) { ExitRowAction(); return; }

        string abs = MakeRowPathAbsolute(path);
        var info = FindInfoByPath(path);
        bool completed = false;

        try
        {
            if (info != null && info.State == SVNFileProtection.ProtectionState.PendingAdd)
            {
                LogRow($"<color=#00E5FF>[ProtectedPanel]</color> Publish (retry): {EscapeForTMP(path)}");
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
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> {EscapeForTMP(ex.Message)}");
        }
        finally
        {
            ExitRowAction();
            if (completed && IsAlive() && isActiveAndEnabled)
                await RefreshProtectedAsync(ensureFreshLockCache: false).ConfigureAwait(true);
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
            await protection.RevertProtectionChangeAsync(MakeRowPathAbsolute(path)).ConfigureAwait(true);
            completed = true;
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Revert failed for {EscapeForTMP(path)}: {EscapeForTMP(ex.Message)}");
        }
        finally
        {
            ExitRowAction();
            if (completed && IsAlive() && isActiveAndEnabled)
                await RefreshProtectedAsync(ensureFreshLockCache: false).ConfigureAwait(true);
        }
    }

    private SVNFileProtection.ProtectionInfo FindInfoByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string target = NormalizeRoot(path);

        lock (_cacheLock)
        {
            if (_lastSnapshot == null) return null;

            foreach (var i in _lastSnapshot)
            {
                if (i == null || string.IsNullOrWhiteSpace(i.Path)) continue;
                if (string.Equals(NormalizeRoot(i.Path), target, StringComparison.OrdinalIgnoreCase))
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

        string cachedRoot;
        lock (_cacheLock)
            cachedRoot = _cacheRoot;

        string root = NormalizeRoot(cachedRoot);
        if (string.IsNullOrEmpty(root))
            root = CurrentNormalizedRoot;

        if (string.IsNullOrEmpty(root)) return p;
        return root + "/" + p.TrimStart('/');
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
            countLabel.text = _rowObjects.Count > 0
                ? $"{_rowObjects.Count} protected"
                : "0 protected";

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

    private bool IsAlive() => this != null && Volatile.Read(ref _destroyed) == 0 && !SVNLogBridge.IsShuttingDown;

    private static string NormalizeRoot(string path) =>
        (path ?? "").Replace('\\', '/').Trim().TrimEnd('/');

    private static string EscapeForTMP(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
        return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
    }

    private void EnqueueOnMainThread(Action action)
    {
        if (action == null || !IsAlive()) return;
        if (UnityMainThreadDispatcher.IsMainThread)
        {
            action();
            return;
        }
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (IsAlive()) action();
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
