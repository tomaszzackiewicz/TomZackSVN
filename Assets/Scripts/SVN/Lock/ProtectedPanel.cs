using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using SVN.Core;

/// <summary>
/// Panel PROTECTED — tabela plików chronionych BEZ migotania.
///
/// === FIX P1 (race przy zmianie projektu):
///   _projectGeneration inkrementowane w OnProjectChangedHandler RAZEM z
///   CancelRefresh. Każdy RefreshProtectedAsync zapamiętuje generację na
///   wejściu i odrzuca wynik jeśli w międzyczasie nastąpiła zmiana projektu.
///   Stary snapshot nie dopina się do UI nowego projektu, _cacheRoot nie
///   jest nadpisywany starym rootem.
///
/// === FIX P1 (delegate -> Func<string,string,Task>): row controller await-uje
///   handler panelu. Panel robi SVN + refresh W handlerze. Brak podwójnego
///   refresha (stare: ActionCompleted + async void w OnRowLock; nowe:
///   Func await + jeden refresh na końcu handlera).
///
/// === FIX P1 (revert): OnRowRevert -> RevertProtectionChangeAsync (moduł
///   SVNFileProtection). Chroni przed utratą treści; raw svn revert cofał
///   też niezacommitowane zmiany content.
///
/// === FIX P2 (timeout): FetchSnapshotWithTimeoutAsync z tokenem, CTS
///   CancelAfter. Timeout NAPRAWDĘ anuluje GetProtectionSnapshotAsync
///   (nie tylko "przestajemy czekać").
///
/// === FIX P2 (root): MakeRowPathAbsolute używa _cacheRoot (root z momentu
///   snapshotu) zamiast svnManager.WorkingDir (może być już inny po zmianie
///   projektu — row operowałby na złym WC).
/// </summary>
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

    private static List<SVNFileProtection.ProtectionInfo> _lastSnapshot;
    private static string _cacheRoot;
    private static DateTime _lastUpdateTimeUtc = DateTime.MinValue;

    private CancellationTokenSource _refreshCts;
    private readonly List<GameObject> _rowObjects = new List<GameObject>();

    // === FIX P1: generacja projektu. Inkrementowana przy zmianie projektu.
    // Każdy RefreshProtectedAsync zapamiętuje ją na wejściu i odrzuca wynik
    // jeśli w międzyczasie nastąpiła zmiana (stary snapshot, stary root).
    private int _projectGeneration;

    private bool HasValidCache =>
        _lastSnapshot != null &&
        svnManager != null &&
        string.Equals(_cacheRoot, svnManager.WorkingDir, StringComparison.OrdinalIgnoreCase);

#if UNITY_EDITOR
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        _lastSnapshot = null;
        _cacheRoot = null;
        _lastUpdateTimeUtc = DateTime.MinValue;
    }
#endif

    // ================= LIFECYCLE =================

    private void Awake()
    {
        Instance = this;
    }

    private void OnEnable()
    {
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;

        if (refreshButton != null)
            refreshButton.onClick.AddListener(Button_Refresh);

        if (svnManager != null)
        {
            svnManager.OnProjectChanged += OnProjectChangedHandler;
            svnManager.OnRepositoryStateChanged += OnRepositoryStateChangedHandler;
        }

        if (HasValidCache && _lastSnapshot.Count > 0)
        {
            RebuildRows(_lastSnapshot);
            UpdateMetaLabels("cached");
        }
        else
        {
            ClearRows();
            ShowPlaceholder("Loading protected files…");
            UpdateMetaLabels();
        }

        RefreshProtectedAsync(ensureFreshLockCache: true);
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
        CancelRefresh();
        if (Instance == this)
            Instance = null;
    }

    // ================= ZMIANA PROJEKTU =================

    private void OnProjectChangedHandler(SVNProject project)
    {
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (this == null) return;

            // === FIX P1: inkrementuj generację ZANIM anulujemy CTS, żeby
            // żaden in-flight refresh nie dopiął swojego snapshotu.
            Interlocked.Increment(ref _projectGeneration);
            CancelRefresh();

            // Invaliduj statyczny cache (także gdy panel nieaktywny).
            _lastSnapshot = null;
            _cacheRoot = null;
            _lastUpdateTimeUtc = DateTime.MinValue;

            if (!isActiveAndEnabled) return;

            ClearRows();
            ShowPlaceholder("Loading protected files…");
            UpdateMetaLabels();

            _ = RefreshAfterProjectSwitchAsync(TimeSpan.FromSeconds(0.75));
        });
    }

    private async Task RefreshAfterProjectSwitchAsync(TimeSpan delay)
    {
        // === FIX P1: capture generation — stary delay nie może odświeżyć
        // nowego projektu (user mógł zmienić projekt dwa razy w 0.75s).
        int myGeneration = Volatile.Read(ref _projectGeneration);

        try { await Task.Delay(delay).ConfigureAwait(false); }
        catch { }

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (this == null || !isActiveAndEnabled) return;
            if (myGeneration != Volatile.Read(ref _projectGeneration)) return;
            RefreshProtectedAsync(ensureFreshLockCache: true);
        });
    }

    private void OnRepositoryStateChangedHandler()
    {
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (this == null || !isActiveAndEnabled) return;
            RefreshProtectedAsync();
        });
    }

    // ================= PUBLIC API =================

    public void Button_Refresh()
        => RefreshProtectedAsync(forceRebuild: true, ensureFreshLockCache: true);

    public void NotifyProtectionChanged()
    {
        UnityMainThreadDispatcher.Enqueue(() => RefreshProtectedAsync());
    }

    // ================= REFRESH =================

    private async void RefreshProtectedAsync(bool forceRebuild = false, bool ensureFreshLockCache = false)
    {
        if (svnManager == null)
        {
            ShowPlaceholder("SVNManager not ready — reopen the panel.", isError: true);
            return;
        }

        var protection = svnManager.GetModule<SVNFileProtection>();
        if (protection == null)
        {
            ShowPlaceholder("SVNFileProtection module unavailable.", isError: true);
            return;
        }

        // === FIX P1: capture generacji i roota na wejściu.
        int myGeneration = Volatile.Read(ref _projectGeneration);
        string myRoot = (svnManager.WorkingDir ?? "").Replace('\\', '/').TrimEnd('/');

        SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));

        var newCts = new CancellationTokenSource();
        _refreshCts = newCts;
        CancellationToken token = newCts.Token;

        if (_rowObjects.Count == 0)
            ShowPlaceholder("Loading protected files…");

        try
        {
            if (ensureFreshLockCache)
            {
                var lockModule = svnManager.GetModule<SVNLock>();
                if (lockModule != null)
                {
                    try
                    {
                        await lockModule.RefreshLockCacheAsync(true).ConfigureAwait(false);
                    }
                    catch { /* nie przerywamy — snapshot może być starszy */ }

                    token.ThrowIfCancellationRequested();
                }
            }

            // === FIX P2: token w FetchSnapshot — timeout NAPRAWDĘ anuluje.
            List<SVNFileProtection.ProtectionInfo> snapshot =
                await FetchSnapshotWithTimeoutAsync(protection, TimeSpan.FromSeconds(30), token)
                    .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (snapshot == null)
                throw new InvalidOperationException("Protection snapshot is NULL.");

            snapshot = snapshot
                .Where(i => i != null)
                .OrderBy(i => i.Path ?? "", StringComparer.OrdinalIgnoreCase)
                .ToList();

            // === FIX P1: sprawdź generację PRZED zapisem cache. Jeśli projekt
            // zmienił się w międzyczasie — snapshot jest nieaktualny.
            if (myGeneration != Volatile.Read(ref _projectGeneration))
                return;

            // Safety: sprawdź root też (belt & suspenders — generacja powinna wystarczyć).
            string currentRoot = (svnManager.WorkingDir ?? "").Replace('\\', '/').TrimEnd('/');
            if (!string.Equals(myRoot, currentRoot, StringComparison.OrdinalIgnoreCase))
                return;

            List<SVNFileProtection.ProtectionInfo> previous = _lastSnapshot;
            bool contentChanged = !SnapshotsEqual(previous, snapshot);

            _lastSnapshot = snapshot;
            _lastUpdateTimeUtc = DateTime.UtcNow;
            _cacheRoot = myRoot;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (token.IsCancellationRequested || this == null) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                HidePlaceholder();

                if (snapshot.Count == 0)
                {
                    ClearRows();
                    ShowPlaceholder("No protected files.");
                    UpdateMetaLabels(forceRebuild ? "refreshed" : null);
                    return;
                }

                if (contentChanged || forceRebuild)
                    RebuildRows(snapshot);

                UpdateMetaLabels(forceRebuild ? "refreshed" : null);
            });
        }
        catch (OperationCanceledException) { /* cancelled */ }
        catch (TimeoutException)
        {
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (token.IsCancellationRequested || this == null) return;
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

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (token.IsCancellationRequested || this == null) return;
                if (myGeneration != Volatile.Read(ref _projectGeneration)) return;

                if (_rowObjects.Count == 0)
                    ShowPlaceholder("Refresh failed — click Refresh to retry.", isError: true);
                else
                    UpdateMetaLabels("refresh failed — showing cache");
            });
        }
    }

    private void CancelRefresh()
    {
        SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _refreshCts, null));
    }

    // === FIX P2: token + CancelAfter — timeout anuluje underlying fetch.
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
            // Timeout (a nie outer cancel) → TimeoutException dla logu.
            throw new TimeoutException();
        }
    }

    private async Task ResyncAfterDelayAsync(TimeSpan delay)
    {
        int myGeneration = Volatile.Read(ref _projectGeneration);
        try { await Task.Delay(delay).ConfigureAwait(false); }
        catch { }

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (this == null || !isActiveAndEnabled) return;
            if (myGeneration != Volatile.Read(ref _projectGeneration)) return;
            RefreshProtectedAsync(ensureFreshLockCache: true);
        });
    }

    // ================= BUILD =================

    private void RebuildRows(List<SVNFileProtection.ProtectionInfo> snapshot)
    {
        ClearRows();

        if (rowsContainer == null || rowPrefab == null)
        {
            Debug.LogError(
                "[ProtectedPanel] rowsContainer / rowPrefab NOT ASSIGNED. Assign in Inspector.");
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

        var row = rowObject.GetComponent<ProtectedRowController>();
        if (row == null)
            row = rowObject.GetComponentInChildren<ProtectedRowController>(true);

        if (row != null)
        {
            // === FIX P1: delegate Func<string,string,Task>. Row controller
            // await-uje handler panelu. Panel robi SVN + refresh w handlerze.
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
        string owner = string.IsNullOrWhiteSpace(info.LockOwner) ? "—" : info.LockOwner;
        return $"{info.Path}   [{info.State}]   lock: {owner}";
    }

    private void ClearRows()
    {
        for (int i = 0; i < _rowObjects.Count; i++)
        {
            var go = _rowObjects[i];
            if (go == null) continue;
            if (go.activeSelf) go.SetActive(false);
            Destroy(go);
        }
        _rowObjects.Clear();
    }

    // ================= HANDLERY WIERSZY =================
    // === FIX P1: async Task zamiast async void. await SVN w handlerze,
    // refresh PO await (jeden raz, nie dwa).

    private async Task OnRowLock(string path, string lockOwner)
    {
        var lockModule = svnManager?.GetModule<SVNLock>();
        if (lockModule == null) return;

        try
        {
            bool ok = await lockModule
                .LockSingleFileAsync(MakeRowPathAbsolute(path))
                .ConfigureAwait(true);

            if (!ok)
                LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Lock not executed (busy/error): {path}");
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Lock failed: {ex.Message}");
        }
        finally
        {
            // Jeden refresh PO zakończeniu SVN — nie dwa.
            RefreshProtectedAsync();
        }
    }

    private async Task OnRowUnlock(string path, string lockOwner)
    {
        var lockModule = svnManager?.GetModule<SVNLock>();
        if (lockModule == null) return;

        try
        {
            bool ok = await lockModule
                .UnlockSingleFileAsync(MakeRowPathAbsolute(path))
                .ConfigureAwait(true);

            if (!ok)
                LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Unlock not executed (busy/error): {path}");
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Unlock failed: {ex.Message}");
        }
        finally
        {
            RefreshProtectedAsync();
        }
    }

    private async Task OnRowUnprotect(string path, string lockOwner)
    {
        var protection = svnManager?.GetModule<SVNFileProtection>();
        if (protection == null) return;

        string abs = MakeRowPathAbsolute(path);
        var info = FindInfoByPath(path);

        try
        {
            if (info != null && info.State == SVNFileProtection.ProtectionState.PendingAdd)
            {
                LogRow($"<color=#00E5FF>[ProtectedPanel]</color> Publish (retry): {path}");
                await protection.ProtectFiles(new List<string> { abs }).ConfigureAwait(true);
            }
            else
            {
                await protection.UnprotectFiles(new List<string> { abs }).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> {ex.Message}");
        }
        finally
        {
            RefreshProtectedAsync();
        }
    }

    private async Task OnRowRevert(string path, string lockOwner)
    {
        // === FIX P1: RevertProtectionChangeAsync zamiast raw svn revert.
        // Chroni przed utratą niezacommitowanej TREŚCI (revert cofałby też content).
        var protection = svnManager?.GetModule<SVNFileProtection>();
        if (protection == null) return;

        try
        {
            await protection.RevertProtectionChangeAsync(MakeRowPathAbsolute(path)).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LogRow($"<color=#FFAA00>[ProtectedPanel]</color> Revert failed for {path}: {ex.Message}");
        }
        finally
        {
            RefreshProtectedAsync();
        }
    }

    private SVNFileProtection.ProtectionInfo FindInfoByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || _lastSnapshot == null)
            return null;

        string target = path.Replace('\\', '/').Trim().TrimEnd('/');

        foreach (var i in _lastSnapshot)
        {
            if (i == null || string.IsNullOrWhiteSpace(i.Path)) continue;
            string p = i.Path.Replace('\\', '/').Trim().TrimEnd('/');
            if (string.Equals(p, target, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return null;
    }

    // === FIX P2: używa _cacheRoot (root snapshotu), nie svnManager.WorkingDir.
    // Stary row z projektu A nie może operować na WC projektu B po zmianie.
    private string MakeRowPathAbsolute(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;

        string p = path.Replace('\\', '/').Trim();
        if (p.IndexOf(':') >= 0) return p; // already absolute

        string root = (_cacheRoot ?? "").Replace('\\', '/').TrimEnd('/');

        // Fallback: snapshot nie zbudowany, użyj aktualnego WorkingDir.
        if (string.IsNullOrEmpty(root))
            root = (svnManager?.WorkingDir ?? "").Replace('\\', '/').TrimEnd('/');

        if (string.IsNullOrEmpty(root)) return p; // safety

        return root + "/" + p.TrimStart('/');
    }

    private void LogRow(string message)
    {
        UnityMainThreadDispatcher.Enqueue(() =>
        {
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
            string when = _lastUpdateTimeUtc == DateTime.MinValue
                ? "—"
                : _lastUpdateTimeUtc.ToLocalTime().ToString("HH:mm:ss");

            updatedLabel.text = string.IsNullOrEmpty(note)
                ? $"Updated: {when}"
                : $"Updated: {when} — {note}";
        }
    }

    // ================= POMOCNICZE =================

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
            if (!Equals(x.State, y.State)) return false;
            if (!string.Equals(x.LockOwner ?? "", y.LockOwner ?? "", StringComparison.Ordinal)) return false;
            if (x.LockIsMine != y.LockIsMine) return false;
        }

        return true;
    }
}