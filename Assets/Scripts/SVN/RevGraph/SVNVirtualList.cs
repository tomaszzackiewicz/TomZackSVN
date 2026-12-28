using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    /// <summary>
    /// Wirtualizowana lista - tworzy tylko widoczne itemy + bufor.
    /// Przy scrollu recyklinguje je (zmienia dane), zamiast tworzyć nowe.
    /// Obsługuje dynamiczną wysokość itemów (rozwijanie/zwijanie).
    /// </summary>
    public class SVNVirtualList : MonoBehaviour
    {
        [Header("Configuration")]
        [SerializeField] private ScrollRect scrollRect;
        [SerializeField] private RectTransform content;
        [SerializeField] private RectTransform viewport;
        [SerializeField] private GameObject itemPrefab;
        [SerializeField] private float itemHeight = 30f;
        [SerializeField] private int bufferCount = 4;

        // Referencja do SVNManager (przekazywana z SVNRevGraph)
        private SVNManager _svnManager;

        private readonly List<SVNGraphItem> _activeItems = new List<SVNGraphItem>(32);
        private readonly Stack<SVNGraphItem> _pool = new Stack<SVNGraphItem>();

        // Śledzenie rzeczywistych wysokości itemów (klucz = dataIndex)
        private readonly Dictionary<int, float> _itemHeights = new Dictionary<int, float>();

        private int _totalItems;
        private float _contentHeight;
        private int _firstVisibleIndex = -1;
        private int _lastVisibleIndex = -1;

        // Delegaty do pobierania danych dla danego indeksu
        public Func<int, SVNRevisionNode> GetNodeAtIndex;
        public Func<int, string> GetBranchNameAtIndex;
        public Func<int, string> GetBranchColorAtIndex;
        public Func<int, string> GetContextLabelAtIndex;
        public Func<int, NodeType> GetNodeTypeAtIndex;
        public Func<int, bool> GetIsBranchPointAtIndex;
        public Func<int, GraphData.NodeInfo> GetDetailsAtIndex;
        public Action<SVNGraphItem> OnItemClicked;

        public int TotalItems => _totalItems;
        public IReadOnlyList<SVNGraphItem> ActiveItems => _activeItems;

        #region Public Setters

        public void SetItemPrefab(GameObject prefab)
        {
            itemPrefab = prefab;
            SVNLogBridge.LogToOutput($"[SVNVirtualList] itemPrefab set to: {prefab?.name}");
        }

        public void SetDefaultItemHeight(float height)
        {
            itemHeight = height;
            SVNLogBridge.LogToOutput($"[SVNVirtualList] default itemHeight set to: {height}");
        }

        public void SetSVNManager(SVNManager manager)
        {
            _svnManager = manager;
            SVNLogBridge.LogToOutput($"[SVNVirtualList] SVNManager set: {manager != null}");
        }

        #endregion

        #region Unity Lifecycle

        private void Awake()
        {
            SVNLogBridge.LogToOutput($"[SVNVirtualList] Awake started");

            if (scrollRect == null) scrollRect = GetComponentInParent<ScrollRect>();
            if (scrollRect == null) scrollRect = GetComponent<ScrollRect>();

            SVNLogBridge.LogToOutput($"[SVNVirtualList] scrollRect found: {scrollRect != null}");

            if (scrollRect != null)
            {
                content = scrollRect.content;
                viewport = scrollRect.viewport != null ? scrollRect.viewport : (RectTransform)scrollRect.transform;
                scrollRect.onValueChanged.AddListener(OnScrollChanged);
                SVNLogBridge.LogToOutput($"[SVNVirtualList] content: {content != null}, viewport: {viewport != null}");
            }
            else
            {
                SVNLogBridge.LogErrorToOutput("[SVNVirtualList] ScrollRect is NULL! Lista nie będzie działać.");
            }

            // Usuń VerticalLayoutGroup i ContentSizeFitter - sami zarządzamy pozycjami
            if (content != null)
            {
                var lg = content.GetComponent<VerticalLayoutGroup>();
                if (lg != null) Destroy(lg);
                var csf = content.GetComponent<ContentSizeFitter>();
                if (csf != null) Destroy(csf);
            }

            SVNLogBridge.LogToOutput($"[SVNVirtualList] Awake completed - itemPrefab: {itemPrefab != null}, itemHeight: {itemHeight}");
        }

        private void OnDestroy()
        {
            if (scrollRect != null)
                scrollRect.onValueChanged.RemoveListener(OnScrollChanged);
        }

        #endregion

        #region Public API

        public void SetTotalItems(int count)
        {
            SVNLogBridge.LogToOutput($"[SVNVirtualList] SetTotalItems({count}) called");

            _totalItems = count;
            _itemHeights.Clear();
            RecalculateContentHeight();

            if (content != null)
            {
                content.sizeDelta = new Vector2(content.sizeDelta.x, _contentHeight);
                SVNLogBridge.LogToOutput($"[SVNVirtualList] Content height set to: {_contentHeight}");
            }
            else
            {
                SVNLogBridge.LogErrorToOutput("[SVNVirtualList] Content is NULL!");
            }

            if (scrollRect != null)
                scrollRect.verticalNormalizedPosition = 1f;

            _firstVisibleIndex = -1;
            _lastVisibleIndex = -1;
            UpdateVisibleItems();
        }

        public void Clear()
        {
            SVNLogBridge.LogToOutput($"[SVNVirtualList] Clear() called");
            for (int i = _activeItems.Count - 1; i >= 0; i--)
            {
                var item = _activeItems[i];
                if (item != null)
                    ReturnToPool(item);
            }
            _activeItems.Clear();
            _totalItems = 0;
            _contentHeight = 0;
            _itemHeights.Clear();
            _firstVisibleIndex = -1;
            _lastVisibleIndex = -1;

            if (content != null)
                content.sizeDelta = new Vector2(content.sizeDelta.x, 0);
        }

        public void Refresh()
        {
            _firstVisibleIndex = -1;
            _lastVisibleIndex = -1;
            UpdateVisibleItems();
        }

        public SVNGraphItem FindItemByDataIndex(int dataIndex)
        {
            for (int i = 0; i < _activeItems.Count; i++)
            {
                if (_activeItems[i] != null && GetDataIndex(_activeItems[i]) == dataIndex)
                    return _activeItems[i];
            }
            return null;
        }

        public void ScrollToIndex(int dataIndex, bool instant = false)
        {
            if (_totalItems == 0 || content == null || viewport == null || scrollRect == null) return;

            float targetY = 0;
            for (int i = 0; i < dataIndex; i++)
                targetY += GetItemHeight(i);

            float maxScroll = _contentHeight - viewport.rect.height;
            if (maxScroll < 0) maxScroll = 0;
            targetY = Mathf.Clamp(targetY, 0, maxScroll);

            float normalized = _contentHeight > 0 ? 1f - (targetY / _contentHeight) : 1f;

            if (instant)
            {
                scrollRect.verticalNormalizedPosition = normalized;
                UpdateVisibleItems();
            }
            else
            {
                StartCoroutine(ScrollToCoroutine(normalized));
            }
        }

        #endregion

        #region Height Management

        private void RecalculateContentHeight()
        {
            _contentHeight = 0;
            for (int i = 0; i < _totalItems; i++)
            {
                _contentHeight += GetItemHeight(i);
            }
        }

        private float GetItemHeight(int dataIndex)
        {
            return _itemHeights.TryGetValue(dataIndex, out float h) ? h : itemHeight;
        }

        public void SetItemHeight(int dataIndex, float height)
        {
            if (dataIndex < 0 || dataIndex >= _totalItems) return;

            float oldHeight = GetItemHeight(dataIndex);
            if (Mathf.Approximately(oldHeight, height)) return;

            _itemHeights[dataIndex] = height;

            SVNLogBridge.LogToOutput($"[SVNVirtualList] Item[{dataIndex}] height changed: {oldHeight} -> {height}");

            RecalculateContentHeight();
            if (content != null)
                content.sizeDelta = new Vector2(content.sizeDelta.x, _contentHeight);

            RepositionAllActiveItems();
        }

        private void RepositionAllActiveItems()
        {
            if (_activeItems.Count == 0) return;

            _activeItems.Sort((a, b) => GetDataIndex(a).CompareTo(GetDataIndex(b)));

            int minDataIndex = GetDataIndex(_activeItems[0]);

            // Oblicz całkowitą wysokość wszystkich itemów POWYŻEJ pierwszego aktywnego
            float offsetY = 0;
            for (int i = 0; i < minDataIndex; i++)
            {
                offsetY += GetItemHeight(i);
            }

            // Pozycjonuj aktywne itemy
            float currentY = offsetY;
            for (int i = 0; i < _activeItems.Count; i++)
            {
                var item = _activeItems[i];
                if (item == null) continue;

                int dataIndex = GetDataIndex(item);
                float itemH = GetItemHeight(dataIndex);

                var rt = item.GetComponent<RectTransform>();
                if (rt != null)
                {
                    rt.anchorMin = new Vector2(0, 1);
                    rt.anchorMax = new Vector2(1, 1);
                    rt.pivot = new Vector2(0.5f, 1);
                    rt.sizeDelta = new Vector2(0, itemH);
                    rt.anchoredPosition = new Vector2(0, -currentY);
                }

                currentY += itemH;
            }
        }

        #endregion

        #region Scroll Handling

        private void OnScrollChanged(Vector2 pos)
        {
            UpdateVisibleItems();
        }

        private void UpdateVisibleItems()
        {
            if (viewport == null || content == null || _totalItems == 0)
            {
                return;
            }

            float viewportHeight = viewport.rect.height;
            float scrollPos = content.anchoredPosition.y;
            if (scrollPos < 0) scrollPos = 0;

            // Znajdź pierwszy widoczny indeks na podstawie rzeczywistych wysokości
            int firstVisible = 0;
            float accumulatedHeight = 0;
            for (int i = 0; i < _totalItems; i++)
            {
                float itemH = GetItemHeight(i);
                if (accumulatedHeight + itemH > scrollPos)
                {
                    firstVisible = i;
                    break;
                }
                accumulatedHeight += itemH;
            }

            int lastVisible = firstVisible;
            accumulatedHeight = 0;
            for (int i = firstVisible; i < _totalItems; i++)
            {
                accumulatedHeight += GetItemHeight(i);
                if (accumulatedHeight > viewportHeight)
                {
                    lastVisible = i;
                    break;
                }
                lastVisible = i;
            }

            // Dodaj bufor
            firstVisible = Mathf.Max(0, firstVisible - bufferCount);
            lastVisible = Mathf.Min(_totalItems - 1, lastVisible + bufferCount);

            if (firstVisible == _firstVisibleIndex && lastVisible == _lastVisibleIndex)
                return;

            _firstVisibleIndex = firstVisible;
            _lastVisibleIndex = lastVisible;

            // Zwróć do puli itemy poza zakresem
            for (int i = _activeItems.Count - 1; i >= 0; i--)
            {
                var item = _activeItems[i];
                if (item == null)
                {
                    _activeItems.RemoveAt(i);
                    continue;
                }

                int dataIndex = GetDataIndex(item);
                if (dataIndex < firstVisible || dataIndex > lastVisible)
                {
                    ReturnToPool(item);
                    _activeItems.RemoveAt(i);
                }
            }

            // Utwórz/zaaktywuj itemy dla nowego zakresu
            for (int dataIndex = firstVisible; dataIndex <= lastVisible; dataIndex++)
            {
                bool exists = false;
                for (int i = 0; i < _activeItems.Count; i++)
                {
                    if (_activeItems[i] != null && GetDataIndex(_activeItems[i]) == dataIndex)
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    var item = GetFromPool();
                    SetDataIndex(item, dataIndex);
                    ConfigureItem(item, dataIndex);
                    _activeItems.Add(item);
                }
            }

            RepositionAllActiveItems();
        }

        #endregion

        #region Item Configuration

        private void ConfigureItem(SVNGraphItem item, int dataIndex)
        {
            if (GetNodeAtIndex == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVNVirtualList] GetNodeAtIndex delegate is NULL!");
                return;
            }

            var node = GetNodeAtIndex(dataIndex);
            var branchName = GetBranchNameAtIndex?.Invoke(dataIndex) ?? "trunk";
            var branchColor = GetBranchColorAtIndex?.Invoke(dataIndex) ?? "#FFFFFF";
            var contextLabel = GetContextLabelAtIndex?.Invoke(dataIndex) ?? "";
            var nodeType = GetNodeTypeAtIndex?.Invoke(dataIndex) ?? NodeType.Unknown;
            var isBranchPoint = GetIsBranchPointAtIndex?.Invoke(dataIndex) ?? false;
            var details = GetDetailsAtIndex?.Invoke(dataIndex) ?? default;

            // Podpinamy callback do itemu
            item.OnHeightChanged = (newHeight) => SetItemHeight(dataIndex, newHeight);

            // Przekazujemy _svnManager żeby przycisk edycji commit message działał
            item.Setup("", node, branchName, branchColor, _svnManager,
                       contextLabel, nodeType, isBranchPoint, details, loadFullDetails: false);

            // Zmierz wysokość od razu po Setup()
            StartCoroutine(MeasureAndSetHeight(item, dataIndex));
        }

        private IEnumerator MeasureAndSetHeight(SVNGraphItem item, int dataIndex)
        {
            yield return null;
            yield return new WaitForEndOfFrame();

            var rt = item.GetComponent<RectTransform>();
            if (rt != null)
            {
                Canvas.ForceUpdateCanvases();
                LayoutRebuilder.ForceRebuildLayoutImmediate(rt);

                float height = rt.rect.height;

                // Fallback tylko jeśli wysokość jest naprawdę mała (< 10)
                // Zwinięty item ma 30 i to jest poprawne!
                if (height < 10) height = itemHeight;

                SetItemHeight(dataIndex, height);
            }
        }

        #endregion

        #region Pool Management

        private const string INDEX_PREFIX = "idx_";

        private int GetDataIndex(SVNGraphItem item)
        {
            if (item == null) return -1;
            string name = item.gameObject.name;
            if (name.StartsWith(INDEX_PREFIX))
            {
                if (int.TryParse(name.Substring(INDEX_PREFIX.Length), out int idx))
                    return idx;
            }
            return -1;
        }

        private void SetDataIndex(SVNGraphItem item, int index)
        {
            if (item == null) return;
            item.gameObject.name = INDEX_PREFIX + index;
        }

        private SVNGraphItem GetFromPool()
        {
            SVNGraphItem item;
            if (_pool.Count > 0)
            {
                item = _pool.Pop();
                if (item == null)
                {
                    var go = Instantiate(itemPrefab, content);
                    item = go.GetComponent<SVNGraphItem>();
                }
                else
                {
                    item.gameObject.SetActive(true);
                    item.transform.SetParent(content, false);
                }
            }
            else
            {
                var go = Instantiate(itemPrefab, content);
                item = go.GetComponent<SVNGraphItem>();
            }
            return item;
        }

        private void ReturnToPool(SVNGraphItem item)
        {
            if (item == null) return;
            item.gameObject.SetActive(false);
            item.transform.SetParent(content, false);
            item.OnHeightChanged = null; // Odepnij callback
            _pool.Push(item);
        }

        #endregion

        #region Scroll Animation

        private IEnumerator ScrollToCoroutine(float targetNormalized)
        {
            float start = scrollRect.verticalNormalizedPosition;
            float t = 0;
            while (t < 1f)
            {
                t += Time.deltaTime * 4f;
                scrollRect.verticalNormalizedPosition = Mathf.Lerp(start, targetNormalized, t);
                yield return null;
            }
            scrollRect.verticalNormalizedPosition = targetNormalized;
            UpdateVisibleItems();
        }

        #endregion
    }
}