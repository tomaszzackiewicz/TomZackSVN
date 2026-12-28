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

    private readonly List<SvnLineController> _pool = new List<SvnLineController>();
    private int _currentVisibleCount;
    private Coroutine _refreshCoroutine;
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
    }

    private void OnDisable()
    {
        StopRefreshCoroutineOnly();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        StopRefreshCoroutineOnly();

        for (int i = 0; i < _pool.Count; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject != null)
                Destroy(ctrl.gameObject);
        }

        _pool.Clear();
        _currentVisibleCount = 0;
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

            var controller = GetOrCreateControllerByIndex(poolIndex);
            if (controller == null)
            {
                _refreshCoroutine = null;
                yield break;
            }

            if (controller.gameObject != null && !controller.gameObject.activeSelf)
                controller.gameObject.SetActive(true);

            element.IsCommitDelegate = isCommitView;

            try
            {
                controller.Setup(element, manager);
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SvnTreeView] Setup failed for '{element.FullPath}': {ex.Message}");
            }

            poolIndex++;
            processedInThisFrame++;

            if (processedInThisFrame >= perFrame)
            {
                processedInThisFrame = 0;
                yield return null;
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

        // 4. Wymuś przeliczenie layoutu.
        content = _scrollRect != null ? _scrollRect.content : null;
        if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && content != null)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(content);
            Canvas.ForceUpdateCanvases();
        }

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
