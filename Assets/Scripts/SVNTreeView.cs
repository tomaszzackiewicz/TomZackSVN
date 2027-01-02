using System;
using System.Collections;
using System.Collections.Generic;
using SVN.Core;
using UnityEngine;
using UnityEngine.UI;

public class SvnTreeView : MonoBehaviour
{
    public GameObject linePrefab;
    public bool isCommitView;

    // Zwiększone z 4 do 50 (lub 100), aby rozwijanie dużych katalogów
    // kończyło się szybko i nie było podatne na przerwanie kliknięciem.
    [SerializeField] private int itemsPerFrame = 50;

    // FIX: budżet czasu na klatkę. Sam limit sztuk nie chroni przed
    // freeze, gdy wiersze trzeba dopiero utworzyć: 50 nowych wierszy
    // w jednej klatce to 50 razy Instantiate plus Awake plus Setup.
    [SerializeField] private float frameBudgetMs = 4f;

    // FIX: pula tworzona z wyprzedzeniem, jeden wiersz na klatkę,
    // w wolnych klatkach startu. Pierwszy wiersz kosztował 16 ms
    // w akcji dispatchera statusu.
    [SerializeField] private int prewarmCount = 24;

    private readonly List<SvnLineController> _pool = new List<SvnLineController>();
    private int _currentVisibleCount;
    private Coroutine _refreshCoroutine;
    private Coroutine _prewarmCoroutine;
    private bool _isDestroyed;

    private ScrollRect _scrollRect;
    private static readonly WaitForEndOfFrame EndOfFrameWait = new WaitForEndOfFrame();

    private Transform ItemParent =>
        (_scrollRect != null && _scrollRect.content != null) ? _scrollRect.content : transform;

    private void Awake()
    {
        _isDestroyed = false;
        _scrollRect = GetComponent<ScrollRect>();
    }

    private void OnEnable()
    {
        _isDestroyed = false;

        if (_prewarmCoroutine == null && linePrefab != null && _pool.Count < prewarmCount)
            _prewarmCoroutine = StartCoroutine(PrewarmPoolRoutine());
    }

    private void OnDisable()
    {
        StopRefreshCoroutineOnly();
        StopPrewarmCoroutineOnly();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        StopRefreshCoroutineOnly();
        StopPrewarmCoroutineOnly();

        for (int i = 0; i < _pool.Count; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject != null)
                Destroy(ctrl.gameObject);
        }

        _pool.Clear();
        _currentVisibleCount = 0;
    }

    private IEnumerator PrewarmPoolRoutine()
    {
        // FIX: start dopiero w klatce 7. Wczesniej index=0 ladowal
        // w klatce 3 razem z prewarmem SVNBar (7 ms plus 11,6 ms
        // drzewa), a klatki 5 i 6 maja wlasna prace startowa.
        for (int i = 0; i < 7; i++)
            yield return null;

        while (!_isDestroyed && !SVNLogBridge.IsShuttingDown && _pool.Count < prewarmCount)
        {
            int index = _pool.Count;
            var watch = System.Diagnostics.Stopwatch.StartNew();

            var controller = GetOrCreateControllerByIndex(index);
            if (controller == null)
                break;

            double createMs = watch.Elapsed.TotalMilliseconds;

            if (controller.gameObject != null)
            {
                // Wymuś Awake i OnEnable teraz, w klatce prewarmu,
                // a nie przy pierwszym renderze statusu.
                if (!controller.gameObject.activeSelf)
                    controller.gameObject.SetActive(true);

                // FIX: pierwszy Setup byl drozszy niz Instantiate,
                // wiec rozgrzewamy tez jego sciezke na atrapach.
                controller.WarmUp();

                controller.gameObject.SetActive(false);
            }

            watch.Stop();
            if (watch.ElapsedMilliseconds >= 4)
                SVNLogBridge.LogWarning(
                    $"[PERF] TreeViewPrewarm view={(isCommitView ? "commit" : "flat")}, " +
                    $"index={index}, create={createMs:F1} ms, " +
                    $"warm={watch.Elapsed.TotalMilliseconds - createMs:F1} ms, pool={_pool.Count}");

            yield return null;
        }

        _prewarmCoroutine = null;
    }

    public void RefreshUI(List<SvnTreeElement> elements, SVNStatus manager)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_refreshCoroutine != null)
        {
            StopRefreshCoroutineOnly();

            // Jeśli poprzednia korutyna została przerwana w połowie, wyłączamy
            // tylko "ogon" powyżej nowego rozmiaru, bez resetowania scrolla.
            int newCount = elements != null ? elements.Count : 0;
            for (int i = newCount; i < _pool.Count; i++)
            {
                var ctrl = _pool[i];
                if (ctrl != null && ctrl.gameObject != null && ctrl.gameObject.activeSelf)
                    ctrl.gameObject.SetActive(false);
            }
        }

        if (linePrefab == null)
        {
            LogErrorSafe("[SvnTreeView] linePrefab is not assigned in Inspector!");
            return;
        }

        if (elements == null || elements.Count == 0)
        {
            ClearView();
            return;
        }

        if (!isActiveAndEnabled)
            return;

        var snapshot = new List<SvnTreeElement>(elements.Count);
        for (int i = 0; i < elements.Count; i++)
        {
            var el = elements[i];
            if (el != null && el.IsVisible)
                snapshot.Add(el);
        }

        if (snapshot.Count == 0)
        {
            ClearView();
            return;
        }

        _refreshCoroutine = StartCoroutine(RefreshUIRoutine(snapshot, manager));
    }

    private IEnumerator RefreshUIRoutine(List<SvnTreeElement> elements, SVNStatus manager)
    {
        // 1. Zapisz pozycję scrolla przed przebudową wierszy.
        Vector2 savedScrollPosition = Vector2.zero;
        RectTransform content = _scrollRect != null ? _scrollRect.content : null;
        if (content != null)
            savedScrollPosition = content.anchoredPosition;

        int processedInThisFrame = 0;
        int poolIndex = 0;
        int perFrame = Math.Max(1, itemsPerFrame);
        int elementsCount = elements.Count;
        int createdInRender = 0;

        // Pomiar samej pracy, bez czasu oczekiwania na kolejne klatki.
        var workWatch = System.Diagnostics.Stopwatch.StartNew();
        var frameWatch = System.Diagnostics.Stopwatch.StartNew();
        var segWatch = new System.Diagnostics.Stopwatch();
        double createMs = 0;
        double activeMs = 0;
        double setupMs = 0;

        // 2. Aktywuj i aktualizuj elementy bez wcześniejszego gaszenia widocznych wierszy.
        for (int i = 0; i < elementsCount; i++)
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            {
                _refreshCoroutine = null;
                yield break;
            }

            var element = elements[i];
            if (element == null || !element.IsVisible)
                continue;

            // FIX: liczymy tylko wiersze utworzone przez ten render.
            // Roznica pool przed i po lapala tez wiersze z prewarmu
            // dzialajacego rownolegle podczas yieldow budzetu.
            if (poolIndex >= _pool.Count)
                createdInRender++;

            segWatch.Restart();
            var controller = GetOrCreateControllerByIndex(poolIndex);
            segWatch.Stop();
            createMs += segWatch.Elapsed.TotalMilliseconds;

            if (controller == null)
            {
                _refreshCoroutine = null;
                yield break;
            }

            if (controller.gameObject != null && !controller.gameObject.activeSelf)
            {
                segWatch.Restart();
                controller.gameObject.SetActive(true);
                segWatch.Stop();
                activeMs += segWatch.Elapsed.TotalMilliseconds;
            }

            element.IsCommitDelegate = isCommitView;

            segWatch.Restart();
            try
            {
                controller.Setup(element, manager);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SvnTreeView] Setup failed for '{element.FullPath}': {ex.Message}");
            }
            segWatch.Stop();
            setupMs += segWatch.Elapsed.TotalMilliseconds;

            poolIndex++;
            processedInThisFrame++;

            // FIX: oddaj klatkę po budżecie czasu, nie tylko po liczbie
            // sztuk. Tworzenie nowych wierszy jest drogie, Setup na
            // wierszu z puli jest tani.
            if (processedInThisFrame >= perFrame ||
                frameWatch.Elapsed.TotalMilliseconds >= frameBudgetMs)
            {
                processedInThisFrame = 0;
                workWatch.Stop();
                yield return null;
                workWatch.Start();
                frameWatch.Restart();
            }
        }

        _currentVisibleCount = poolIndex;

        // 3. Dezaktywuj tylko nadmiarowe elementy na końcu puli.
        int currentPoolCount = _pool.Count;
        for (int i = poolIndex; i < currentPoolCount; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject != null && ctrl.gameObject.activeSelf)
                ctrl.gameObject.SetActive(false);
        }

        workWatch.Stop();

        // 4. Wymuś przeliczenie layoutu contentu, bez przebudowy całego canvasu.
        long layoutMs = 0;
        content = _scrollRect != null ? _scrollRect.content : null;
        if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && content != null)
        {
            var layoutWatch = System.Diagnostics.Stopwatch.StartNew();
            LayoutRebuilder.ForceRebuildLayoutImmediate(content);
            layoutWatch.Stop();
            layoutMs = layoutWatch.ElapsedMilliseconds;
        }

        if (workWatch.ElapsedMilliseconds + layoutMs >= 4)
            SVNLogBridge.LogWarning(
                $"[PERF] TreeViewRender view={(isCommitView ? "commit" : "flat")}, " +
                $"rows={poolIndex}, created={createdInRender}, " +
                $"loop={workWatch.ElapsedMilliseconds} ms, create={createMs:F1} ms, " +
                $"active={activeMs:F1} ms, setup={setupMs:F1} ms, " +
                $"layout={layoutMs} ms, pool={_pool.Count}");

        // 5. Zaczekaj na stabilizację i przywróć pozycję scrolla.
        yield return null;
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
        {
            _refreshCoroutine = null;
            yield break;
        }

        yield return EndOfFrameWait;
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
        {
            _refreshCoroutine = null;
            yield break;
        }

        content = _scrollRect != null ? _scrollRect.content : null;
        if (content != null)
            content.anchoredPosition = savedScrollPosition;

        _refreshCoroutine = null;
    }

    private SvnLineController GetOrCreateControllerByIndex(int index)
    {
        Transform parent = ItemParent;

        while (index >= _pool.Count)
        {
            GameObject newObj = Instantiate(linePrefab, parent);
            var ctrl = newObj != null ? newObj.GetComponent<SvnLineController>() : null;

            if (ctrl == null)
            {
                LogErrorSafe("[SvnTreeView] linePrefab has no SvnLineController component!");
                if (newObj != null)
                    Destroy(newObj);
                return null;
            }

            _pool.Add(ctrl);
        }

        return _pool[index];
    }

    public void ClearView()
    {
        StopRefreshCoroutineOnly();
        _currentVisibleCount = 0;

        int poolCount = _pool.Count;
        for (int i = 0; i < poolCount; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject != null && ctrl.gameObject.activeSelf)
                ctrl.gameObject.SetActive(false);
        }

        TrimPool();
    }

    private void StopRefreshCoroutineOnly()
    {
        if (_refreshCoroutine == null)
            return;

        try { StopCoroutine(_refreshCoroutine); }
        catch { }
        finally { _refreshCoroutine = null; }
    }

    private void StopPrewarmCoroutineOnly()
    {
        if (_prewarmCoroutine == null)
            return;

        try { StopCoroutine(_prewarmCoroutine); }
        catch { }
        finally { _prewarmCoroutine = null; }
    }

    private void TrimPool()
    {
        int keepCount = Math.Max(50, _currentVisibleCount + 50);

        if (_pool.Count > keepCount)
        {
            for (int i = _pool.Count - 1; i >= keepCount; i--)
            {
                var ctrl = _pool[i];
                if (ctrl != null && ctrl.gameObject != null)
                    Destroy(ctrl.gameObject);
                _pool.RemoveAt(i);
            }
        }
    }

    public void FilterTree(string filterText)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int count = Mathf.Min(_currentVisibleCount, _pool.Count);
        for (int i = 0; i < count; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject != null && ctrl.gameObject.activeSelf)
                ctrl.ApplyFilter(filterText);
        }
    }

    private static void LogErrorSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogError(message); }
        catch { }
    }
}