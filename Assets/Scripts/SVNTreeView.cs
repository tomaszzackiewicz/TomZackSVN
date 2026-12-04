using UnityEngine;
using UnityEngine.UI;
using System;
using System.Collections;
using System.Collections.Generic;
using SVN.Core;

public class SvnTreeView : MonoBehaviour
{
    public GameObject linePrefab;
    public bool isCommitView;

    // POPRAWKA 1: Zwiększono z 4 do 50 (lub 100). 
    // Dzięki temu rozwijanie dużych folderów trwa ułamek sekundy, 
    // uniemożliwiając przypadkowe przerwanie przez kliknięcie.
    [SerializeField] private int itemsPerFrame = 50;

    private List<SvnLineController> _pool = new List<SvnLineController>();
    private int _currentVisibleCount = 0;
    private Coroutine _refreshCoroutine;

    private ScrollRect _scrollRect;
    private static readonly WaitForEndOfFrame _endOfFrameWait = new WaitForEndOfFrame();

    private void Awake()
    {
        _scrollRect = GetComponent<ScrollRect>();
    }

    public void RefreshUI(List<SvnTreeElement> elements, SVNStatus manager)
    {
        if (_refreshCoroutine != null)
        {
            StopCoroutine(_refreshCoroutine);
            _refreshCoroutine = null;

            // POPRAWKA 2: Zabezpieczenie przed przerwaniem w połowie.
            // Jeśli stara korutyna została zabita, elementy w puli powyżej nowego 
            // zakresu mogą być nadal aktywne ze starymi danymi. Dezaktywujemy 
            // tylko ten "ogon", co jest bezpieczne i nie resetuje pozycji scrolla.
            int newCount = elements != null ? elements.Count : 0;
            for (int i = newCount; i < _pool.Count; i++)
            {
                if (_pool[i] != null && _pool[i].gameObject.activeSelf)
                {
                    _pool[i].gameObject.SetActive(false);
                }
            }
        }

        if (linePrefab == null)
        {
            SVNLogBridge.LogError("[SvnTreeView] linePrefab is not assigned in Inspector!");
            return;
        }

        if (elements == null || elements.Count == 0)
        {
            ClearView();
            return;
        }

        _refreshCoroutine = StartCoroutine(RefreshUIRoutine(elements, manager));
    }

    private IEnumerator RefreshUIRoutine(List<SvnTreeElement> elements, SVNStatus manager)
    {
        // 1. ZAPISZ POZYCJĘ SCROLLA
        Vector2 savedScrollPosition = Vector2.zero;
        if (_scrollRect != null && _scrollRect.content != null)
        {
            savedScrollPosition = _scrollRect.content.anchoredPosition;
        }

        int processedInThisFrame = 0;
        int poolIndex = 0;
        int perFrame = Math.Max(1, itemsPerFrame);
        int elementsCount = elements.Count;

        // 2. AKTYWUJ I AKTUALIZUJ ELEMENTY (NIE WYŁĄCZAJ ICH WCZEŚNIEJ!)
        for (int i = 0; i < elementsCount; i++)
        {
            var element = elements[i];
            if (element == null || !element.IsVisible) continue;

            var controller = GetOrCreateControllerByIndex(poolIndex);
            if (controller == null)
            {
                _refreshCoroutine = null;
                yield break;
            }

            if (!controller.gameObject.activeSelf)
            {
                controller.gameObject.SetActive(true);
            }

            element.IsCommitDelegate = isCommitView;

            try
            {
                controller.Setup(element, manager);
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[SvnTreeView] Setup failed for '{element.FullPath}': {ex.Message}");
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

        // 3. DEZAKTYWUJ TYLKO NADMIAROWE ELEMENTY (NA SAMYM KOŃCU!)
        int currentPoolCount = _pool.Count;
        for (int i = poolIndex; i < currentPoolCount; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject.activeSelf)
            {
                ctrl.gameObject.SetActive(false);
            }
        }

        // 4. WYMUŚ PRZELICZENIE LAYOUTU
        if (_scrollRect != null && _scrollRect.content != null)
        {
            LayoutRebuilder.ForceRebuildLayoutImmediate(_scrollRect.content);
            Canvas.ForceUpdateCanvases();
        }

        // 5. ZACZEKAJ NA STABILIZACJĘ I PRZYWRÓĆ POZYCJĘ
        yield return null;
        yield return _endOfFrameWait;

        if (_scrollRect != null && _scrollRect.content != null)
        {
            _scrollRect.content.anchoredPosition = savedScrollPosition;
        }

        _refreshCoroutine = null;
    }

    private SvnLineController GetOrCreateControllerByIndex(int index)
    {
        while (index >= _pool.Count)
        {
            GameObject newObj = Instantiate(linePrefab, transform);
            var ctrl = newObj != null ? newObj.GetComponent<SvnLineController>() : null;

            if (ctrl == null)
            {
                SVNLogBridge.LogError("[SvnTreeView] linePrefab has no SvnLineController component!");
                if (newObj != null) Destroy(newObj);
                return null;
            }

            _pool.Add(ctrl);
        }

        return _pool[index];
    }

    public void ClearView()
    {
        if (_refreshCoroutine != null)
        {
            StopCoroutine(_refreshCoroutine);
            _refreshCoroutine = null;
        }

        _currentVisibleCount = 0;

        int poolCount = _pool.Count;
        for (int i = 0; i < poolCount; i++)
        {
            var ctrl = _pool[i];
            if (ctrl != null && ctrl.gameObject.activeSelf)
                ctrl.gameObject.SetActive(false);
        }

        TrimPool();
    }

    private void TrimPool()
    {
        int keepCount = Math.Max(50, _currentVisibleCount + 50);

        if (_pool.Count > keepCount)
        {
            for (int i = _pool.Count - 1; i >= keepCount; i--)
            {
                if (_pool[i] != null)
                {
                    Destroy(_pool[i].gameObject);
                }
                _pool.RemoveAt(i);
            }
        }
    }

    public void FilterTree(string filterText)
    {
        int count = Mathf.Min(_currentVisibleCount, _pool.Count);

        for (int i = 0; i < count; i++)
        {
            if (_pool[i] != null)
            {
                _pool[i].ApplyFilter(filterText);
            }
        }
    }
}