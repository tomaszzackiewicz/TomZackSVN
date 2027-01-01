using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    /// <summary>
    /// Wirtualizowana lista rewizji.
    /// Tworzy tylko widoczne itemy plus bufor i recyklinguje je przy scrollu.
    /// Wysokości są trzymane w drzewie Fenwicka, więc szukanie zakresu,
    /// offset itemu i zmiana wysokości kosztują O(log N), a nie O(N).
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
        [SerializeField] private int prewarmPerFrame = 2;
        // Budzet czasu na konfiguracje wierszy w jednej klatce.
        // Instantiate + Setup wszystkich widocznych wierszy naraz
        // zamrazalo aplikacje na moment przy ladowaniu grafu.
        // Teraz wiersze pojawiaja sie stopniowo, po kilka na klatke,
        // a aplikacja caly czas odpowiada.
        [SerializeField] private float configureBudgetMs = 2f;
        [SerializeField] private int configureMaxPerFrame = 4;
        // Domyślnie zwinięty wiersz ma stałą wysokość: mierzymy tylko
        // pierwsze 3 itemy jako próbkę, zamiast każdy przy scrollu.
        // Włącz, tylko jeżeli wiersze naprawdę mają różną wysokość.
        [SerializeField] private bool measureEveryCollapsedItem = false;

        private SVNManager _svnManager;

        private readonly List<SVNGraphItem> _activeItems = new List<SVNGraphItem>(32);
        private readonly Stack<SVNGraphItem> _pool = new Stack<SVNGraphItem>();
        private readonly HashSet<SVNGraphItem> _pooledItems = new HashSet<SVNGraphItem>();

        private readonly Dictionary<int, SVNGraphItem> _activeByIndex =
            new Dictionary<int, SVNGraphItem>();
        private readonly Dictionary<SVNGraphItem, int> _itemDataIndices =
            new Dictionary<SVNGraphItem, int>();
        private readonly Dictionary<SVNGraphItem, int> _itemVersions =
            new Dictionary<SVNGraphItem, int>();
        private readonly Dictionary<SVNGraphItem, RectTransform> _itemRectTransforms =
            new Dictionary<SVNGraphItem, RectTransform>();

        private float[] _heights;
        private bool[] _hasCustomHeight;
        private double[] _bit;
        private double _contentHeight;

        private int _totalItems;
        private int _firstVisibleIndex = -1;
        private int _lastVisibleIndex = -1;

        private bool _initialized;
        private bool _scrollListenerAdded;
        private bool _suppressScrollCallback;
        private bool _isAnimatingScroll;
        private bool _missingPrefabLogged;
        private bool _invalidPrefabLogged;
        private Coroutine _scrollCoroutine;
        private Coroutine _measureCoroutine;
        private Coroutine _prewarmCoroutine;
        private Coroutine _configureCoroutine;

        private struct PendingConfigure
        {
            public int DataIndex;
            public bool PreserveState;
        }

        private readonly Queue<PendingConfigure> _pendingConfigure =
            new Queue<PendingConfigure>();

        // Wolane po kazdej paczce skonfigurowanych wierszy, zeby panel
        // mogl nalozyc selekcje i highlight na nowe wiersze.
        public event Action OnVisibleItemsConfigured;

        private readonly Dictionary<long, float> _measuredHeights =
            new Dictionary<long, float>();
        private float _collapsedBaseHeight = -1f;
        private int _collapsedBaseSamplesQueued;

        private struct PendingMeasure
        {
            public SVNGraphItem Item;
            public int DataIndex;
            public int Version;
            public long Revision;
            public bool IsBaseSample;
        }

        private readonly List<PendingMeasure> _pendingMeasures = new List<PendingMeasure>(32);

        // Delegaty do pobierania danych dla danego indeksu.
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
        public float ContentHeight => (float)_contentHeight;

        #region Public setters

        public void SetItemPrefab(GameObject prefab)
        {
            if (itemPrefab == prefab)
                return;

            itemPrefab = prefab;
            _missingPrefabLogged = false;
            _invalidPrefabLogged = false;

            DestroyPooledItems();
            DestroyActiveItems();
            _measuredHeights.Clear();
            _collapsedBaseHeight = -1f;
            _collapsedBaseSamplesQueued = 0;

            _firstVisibleIndex = -1;
            _lastVisibleIndex = -1;

            if (_totalItems > 0)
                UpdateVisibleItems(forceConfigureExisting: true);

            StartPrewarmIfNeeded();
        }

        public void SetDefaultItemHeight(float height)
        {
            if (float.IsNaN(height) || float.IsInfinity(height))
                return;

            height = Mathf.Max(1f, height);
            if (Mathf.Approximately(itemHeight, height))
                return;

            itemHeight = height;
            _measuredHeights.Clear();
            _collapsedBaseHeight = -1f;
            _collapsedBaseSamplesQueued = 0;

            if (_totalItems <= 0 || _heights == null)
                return;

            for (int i = 0; i < _totalItems; i++)
            {
                if (!_hasCustomHeight[i])
                    _heights[i] = itemHeight;
            }

            BuildFenwick();
            UpdateContentSize();
            RepositionActiveItems();
            UpdateVisibleItems();
        }

        public void SetSVNManager(SVNManager manager)
        {
            if (_svnManager == manager)
                return;

            _svnManager = manager;

            if (_activeItems.Count > 0)
                Refresh();
        }

        #endregion

        #region Unity lifecycle

        private void Awake()
        {
            itemHeight = Mathf.Max(1f, itemHeight);
            bufferCount = Mathf.Clamp(bufferCount, 0, 50);
            prewarmPerFrame = Mathf.Clamp(prewarmPerFrame, 1, 8);
            configureBudgetMs = Mathf.Clamp(configureBudgetMs, 0.5f, 8f);
            configureMaxPerFrame = Mathf.Clamp(configureMaxPerFrame, 1, 16);
            EnsureInitialized();
        }

        private void OnEnable()
        {
            EnsureInitialized();

            if (_totalItems > 0)
            {
                _firstVisibleIndex = -1;
                _lastVisibleIndex = -1;
                UpdateVisibleItems();
            }

            StartMeasureCoroutineIfNeeded();
            StartPrewarmIfNeeded();
        }

        private void OnDisable()
        {
            StopAllCoroutines();
            _scrollCoroutine = null;
            _measureCoroutine = null;
            _prewarmCoroutine = null;
            _configureCoroutine = null;
            _isAnimatingScroll = false;
        }

        private void OnDestroy()
        {
            if (scrollRect != null && _scrollListenerAdded)
                scrollRect.onValueChanged.RemoveListener(OnScrollChanged);

            _scrollListenerAdded = false;
        }

        private void EnsureInitialized()
        {
            if (scrollRect == null)
                scrollRect = GetComponentInParent<ScrollRect>();
            if (scrollRect == null)
                scrollRect = GetComponent<ScrollRect>();

            if (scrollRect != null)
            {
                if (scrollRect.content != null)
                    content = scrollRect.content;

                if (scrollRect.viewport != null)
                    viewport = scrollRect.viewport;
                else if (viewport == null)
                    viewport = scrollRect.transform as RectTransform;

                if (!_scrollListenerAdded)
                {
                    scrollRect.onValueChanged.AddListener(OnScrollChanged);
                    _scrollListenerAdded = true;
                }
            }

            if (content == null)
                content = transform as RectTransform;

            if (content != null)
            {
                var layoutGroup = content.GetComponent<VerticalLayoutGroup>();
                if (layoutGroup != null)
                {
                    layoutGroup.enabled = false;
                    Destroy(layoutGroup);
                }

                var sizeFitter = content.GetComponent<ContentSizeFitter>();
                if (sizeFitter != null)
                {
                    sizeFitter.enabled = false;
                    Destroy(sizeFitter);
                }

                content.anchorMin = new Vector2(0f, 1f);
                content.anchorMax = new Vector2(1f, 1f);
                content.pivot = new Vector2(0.5f, 1f);
            }

            _initialized = scrollRect != null && content != null && viewport != null;
        }

        #endregion

        #region Public API

        public void SetTotalItems(int count)
        {
            EnsureInitialized();
            StopScrollAnimation();

            _totalItems = Mathf.Max(0, count);
            _pendingConfigure.Clear();

            EnsureHeightCapacity(_totalItems);

            float baseHeight = _collapsedBaseHeight > 0f
                ? _collapsedBaseHeight
                : itemHeight;

            for (int i = 0; i < _totalItems; i++)
            {
                _heights[i] = baseHeight;
                _hasCustomHeight[i] = false;
            }

            BuildFenwick();

            ReturnAllActiveItemsToPool();

            _firstVisibleIndex = -1;
            _lastVisibleIndex = -1;

            UpdateContentSize();

            if (content != null)
                content.anchoredPosition = new Vector2(0f, 0f);

            SetNormalizedPositionSilently(1f);
            UpdateVisibleItems(forceConfigureExisting: true);
            StartPrewarmIfNeeded();
        }

        public void Clear()
        {
            EnsureInitialized();
            StopScrollAnimation();

            ReturnAllActiveItemsToPool();

            _totalItems = 0;
            _contentHeight = 0;
            _firstVisibleIndex = -1;
            _lastVisibleIndex = -1;
            _pendingMeasures.Clear();
            _pendingConfigure.Clear();

            if (_bit != null)
                Array.Clear(_bit, 0, _bit.Length);

            UpdateContentSize();

            if (content != null)
                content.anchoredPosition = new Vector2(0f, 0f);

            SetNormalizedPositionSilently(1f);
        }

        public void Refresh()
        {
            EnsureInitialized();

            if (_totalItems <= 0)
                return;

            UpdateVisibleItems(forceConfigureExisting: true, preserveState: true);
        }

        public SVNGraphItem FindItemByDataIndex(int dataIndex)
        {
            return _activeByIndex.TryGetValue(dataIndex, out var item) ? item : null;
        }

        public bool TryGetDataIndex(SVNGraphItem item, out int dataIndex)
        {
            dataIndex = -1;
            return item != null && _itemDataIndices.TryGetValue(item, out dataIndex);
        }

        public int GetDataIndex(SVNGraphItem item)
        {
            return TryGetDataIndex(item, out int dataIndex) ? dataIndex : -1;
        }

        public float GetItemHeight(int dataIndex)
        {
            if (dataIndex < 0 || dataIndex >= _totalItems || _heights == null)
                return itemHeight;

            return _heights[dataIndex];
        }

        public float GetOffsetForIndex(int dataIndex)
        {
            dataIndex = Mathf.Clamp(dataIndex, 0, _totalItems);
            return (float)PrefixHeight(dataIndex);
        }

        public void ScrollToIndex(int dataIndex, bool instant = false)
        {
            EnsureInitialized();

            if (_totalItems <= 0 || scrollRect == null || content == null || viewport == null)
                return;

            dataIndex = Mathf.Clamp(dataIndex, 0, _totalItems - 1);

            double targetY = PrefixHeight(dataIndex);
            double maxScroll = Math.Max(0d, _contentHeight - viewport.rect.height);
            targetY = Math.Max(0d, Math.Min(targetY, maxScroll));

            float normalized = maxScroll <= 0d
                ? 1f
                : 1f - (float)(targetY / maxScroll);

            StopScrollAnimation();

            if (instant || !gameObject.activeInHierarchy)
            {
                content.anchoredPosition = new Vector2(0f, (float)targetY);
                SetNormalizedPositionSilently(normalized);
                UpdateVisibleItems();
            }
            else
            {
                _scrollCoroutine = StartCoroutine(ScrollToCoroutine(normalized));
            }
        }

        #endregion

        #region Heights and Fenwick tree

        private void EnsureHeightCapacity(int count)
        {
            if (_heights != null && _heights.Length >= count)
                return;

            int capacity = 1024;
            while (capacity < count)
                capacity *= 2;

            _heights = new float[capacity];
            _hasCustomHeight = new bool[capacity];
            _bit = new double[capacity + 2];
        }

        private void BuildFenwick()
        {
            _contentHeight = 0;

            if (_bit == null)
                return;

            Array.Clear(_bit, 0, Math.Min(_bit.Length, _totalItems + 2));

            for (int i = 1; i <= _totalItems; i++)
            {
                _bit[i] += _heights[i - 1];
                _contentHeight += _heights[i - 1];

                int parent = i + (i & -i);
                if (parent <= _totalItems)
                    _bit[parent] += _bit[i];
            }
        }

        private void AddHeightDelta(int dataIndex, double delta)
        {
            for (int i = dataIndex + 1; i <= _totalItems; i += i & -i)
                _bit[i] += delta;
        }

        private double PrefixHeight(int itemCount)
        {
            itemCount = Mathf.Clamp(itemCount, 0, _totalItems);

            double sum = 0;
            for (int i = itemCount; i > 0; i -= i & -i)
                sum += _bit[i];

            return sum;
        }

        private int FindIndexAtOffset(double offset)
        {
            if (_totalItems <= 0)
                return -1;

            if (offset <= 0d)
                return 0;

            if (offset >= _contentHeight)
                return _totalItems - 1;

            int index = 0;
            int step = 1;
            while ((step << 1) <= _totalItems)
                step <<= 1;

            for (; step > 0; step >>= 1)
            {
                int next = index + step;
                if (next <= _totalItems && _bit[next] <= offset)
                {
                    offset -= _bit[next];
                    index = next;
                }
            }

            return Mathf.Min(index, _totalItems - 1);
        }

        public void SetItemHeight(int dataIndex, float height)
        {
            if (!SetItemHeightInternal(dataIndex, height))
                return;

            UpdateContentSize();
            RepositionActiveItems();
            UpdateVisibleItems();
        }

        private bool SetItemHeightInternal(int dataIndex, float height)
        {
            if (dataIndex < 0 || dataIndex >= _totalItems || _heights == null)
                return false;

            if (float.IsNaN(height) || float.IsInfinity(height))
                return false;

            height = Mathf.Max(1f, height);

            float oldHeight = _heights[dataIndex];
            if (Mathf.Approximately(oldHeight, height))
            {
                _hasCustomHeight[dataIndex] = true;
                return false;
            }

            _heights[dataIndex] = height;
            _hasCustomHeight[dataIndex] = true;

            double delta = height - oldHeight;
            _contentHeight += delta;
            AddHeightDelta(dataIndex, delta);

            return true;
        }

        private void UpdateContentSize()
        {
            if (content == null)
                return;

            content.sizeDelta = new Vector2(
                content.sizeDelta.x,
                (float)Math.Max(0d, _contentHeight));
        }

        private void RepositionActiveItems()
        {
            if (_activeItems.Count == 0)
                return;

            int firstIndex = -1;
            for (int i = 0; i < _activeItems.Count; i++)
            {
                if (_activeItems[i] == null)
                    continue;

                firstIndex = GetDataIndex(_activeItems[i]);
                if (firstIndex >= 0)
                    break;
            }

            if (firstIndex < 0)
                return;

            double currentY = PrefixHeight(firstIndex);

            for (int i = 0; i < _activeItems.Count; i++)
            {
                var item = _activeItems[i];
                if (item == null)
                    continue;

                int dataIndex = GetDataIndex(item);
                if (dataIndex < 0 || dataIndex >= _totalItems)
                    continue;

                // Aktywne itemy są ciągłym zakresem, ale po błędzie puli
                // bezpieczniej policzyć offset bezpośrednio z drzewa.
                if (i > 0 && dataIndex != GetDataIndex(_activeItems[i - 1]) + 1)
                    currentY = PrefixHeight(dataIndex);

                float height = _heights[dataIndex];
                var rt = GetItemRectTransform(item);

                if (rt != null)
                {
                    rt.anchorMin = new Vector2(0f, 1f);
                    rt.anchorMax = new Vector2(1f, 1f);
                    rt.pivot = new Vector2(0.5f, 1f);
                    rt.sizeDelta = new Vector2(0f, height);
                    rt.anchoredPosition = new Vector2(0f, (float)-currentY);
                }

                currentY += height;
            }
        }

        #endregion

        #region Scroll handling

        private void OnScrollChanged(Vector2 position)
        {
            if (_suppressScrollCallback)
                return;

            if (_isAnimatingScroll)
                StopScrollAnimation();

            UpdateVisibleItems();
        }

        private void UpdateVisibleItems(
            bool forceConfigureExisting = false,
            bool preserveState = false)
        {
            EnsureInitialized();

            if (!_initialized || _totalItems <= 0)
                return;

            float viewportHeight = Mathf.Max(viewport.rect.height, itemHeight);
            double maxScroll = Math.Max(0d, _contentHeight - viewportHeight);
            double scrollPos = Math.Max(0d, Math.Min(content.anchoredPosition.y, maxScroll));

            int firstVisible = FindIndexAtOffset(scrollPos);
            double endOffset = scrollPos + viewportHeight;

            int lastVisible = endOffset >= _contentHeight
                ? _totalItems - 1
                : FindIndexAtOffset(Math.Max(scrollPos, endOffset - 0.01d));

            int buffer = Mathf.Clamp(bufferCount, 0, 50);
            firstVisible = Mathf.Max(0, firstVisible - buffer);
            lastVisible = Mathf.Min(_totalItems - 1, lastVisible + buffer);

            bool rangeUnchanged =
                firstVisible == _firstVisibleIndex &&
                lastVisible == _lastVisibleIndex;

            if (rangeUnchanged && !forceConfigureExisting)
                return;

            _firstVisibleIndex = firstVisible;
            _lastVisibleIndex = lastVisible;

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
                    ReturnToPool(item);
            }

            // NIE konfigurujemy wierszy synchronicznie. Wszystkie widoczne
            // Instantiate + Setup w jednej klatce zamrazaly aplikacje.
            // Kolejka jest przebudowywana przy kazdej zmianie zakresu,
            // wiec przy szybkim scrollu nie konfigurujemy nieaktualnych
            // indeksow, a coroutine robi po kilka wierszy na klatke
            // w budzecie czasu.
            _pendingConfigure.Clear();

            for (int dataIndex = firstVisible; dataIndex <= lastVisible; dataIndex++)
            {
                bool exists = _activeByIndex.TryGetValue(dataIndex, out var existing) &&
                              existing != null;

                if (exists && !forceConfigureExisting)
                    continue;

                _pendingConfigure.Enqueue(new PendingConfigure
                {
                    DataIndex = dataIndex,
                    PreserveState = exists && preserveState
                });
            }

            RebuildActiveItemsList();
            RepositionActiveItems();
            StartConfigureCoroutineIfNeeded();
        }

        private void RebuildActiveItemsList()
        {
            _activeItems.Clear();

            if (_firstVisibleIndex < 0 || _lastVisibleIndex < _firstVisibleIndex)
                return;

            for (int dataIndex = _firstVisibleIndex;
                 dataIndex <= _lastVisibleIndex;
                 dataIndex++)
            {
                if (_activeByIndex.TryGetValue(dataIndex, out var item) && item != null)
                    _activeItems.Add(item);
            }
        }

        private void StartConfigureCoroutineIfNeeded()
        {
            if (_configureCoroutine != null || _pendingConfigure.Count == 0)
                return;

            if (!gameObject.activeInHierarchy)
                return;

            _configureCoroutine = StartCoroutine(ProcessPendingConfigure());
        }

        private IEnumerator ProcessPendingConfigure()
        {
            while (_pendingConfigure.Count > 0)
            {
                var stopwatch = Stopwatch.StartNew();
                int processed = 0;
                int maxPerFrame = Mathf.Clamp(configureMaxPerFrame, 1, 16);
                double budgetMs = Mathf.Clamp(configureBudgetMs, 0.5f, 8f);

                while (_pendingConfigure.Count > 0 &&
                       processed < maxPerFrame &&
                       (processed == 0 ||
                        stopwatch.Elapsed.TotalMilliseconds < budgetMs))
                {
                    var pending = _pendingConfigure.Dequeue();
                    int dataIndex = pending.DataIndex;

                    // Zakres mogl sie zmienic od zakolejkowania.
                    if (dataIndex < _firstVisibleIndex ||
                        dataIndex > _lastVisibleIndex ||
                        dataIndex >= _totalItems)
                    {
                        continue;
                    }

                    if (!_activeByIndex.TryGetValue(dataIndex, out var item) ||
                        item == null)
                    {
                        item = GetFromPool();
                        if (item == null)
                            continue;

                        _activeByIndex[dataIndex] = item;
                        _itemDataIndices[item] = dataIndex;
                        pending.PreserveState = false;
                    }

                    ConfigureItem(item, dataIndex, pending.PreserveState);
                    processed++;
                }

                if (processed > 0)
                {
                    RebuildActiveItemsList();
                    RepositionActiveItems();

                    try { OnVisibleItemsConfigured?.Invoke(); }
                    catch { }
                }

                if (_pendingConfigure.Count > 0)
                    yield return null;
            }

            _configureCoroutine = null;
        }

        private void SetNormalizedPositionSilently(float normalized)
        {
            if (scrollRect == null)
                return;

            _suppressScrollCallback = true;
            scrollRect.verticalNormalizedPosition = Mathf.Clamp01(normalized);
            _suppressScrollCallback = false;
        }

        private void StopScrollAnimation()
        {
            if (_scrollCoroutine != null)
            {
                StopCoroutine(_scrollCoroutine);
                _scrollCoroutine = null;
            }

            _isAnimatingScroll = false;
        }

        private IEnumerator ScrollToCoroutine(float targetNormalized)
        {
            _isAnimatingScroll = true;

            float start = scrollRect.verticalNormalizedPosition;
            float elapsed = 0f;
            const float duration = 0.25f;

            while (elapsed < duration)
            {
                if (scrollRect == null)
                    break;

                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                t = t * t * (3f - 2f * t);

                SetNormalizedPositionSilently(Mathf.Lerp(start, targetNormalized, t));
                UpdateVisibleItems();

                yield return null;
            }

            if (scrollRect != null)
            {
                SetNormalizedPositionSilently(targetNormalized);
                UpdateVisibleItems();
            }

            _scrollCoroutine = null;
            _isAnimatingScroll = false;
        }

        #endregion

        #region Item configuration

        private void ConfigureItem(
            SVNGraphItem item,
            int dataIndex,
            bool preserveState)
        {
            if (item == null || dataIndex < 0 || dataIndex >= _totalItems)
                return;

            bool wasExpanded = preserveState && item.IsExpanded;
            bool wasSelected = preserveState && item.IsSelected;

            int version = _itemVersions.TryGetValue(item, out int currentVersion)
                ? currentVersion + 1
                : 1;
            _itemVersions[item] = version;

            SVNRevisionNode node = null;
            string branchName = "trunk";
            string branchColor = "#FFFFFF";
            string contextLabel = string.Empty;
            NodeType nodeType = NodeType.Unknown;
            bool isBranchPoint = false;
            GraphData.NodeInfo details = default;

            try
            {
                node = GetNodeAtIndex?.Invoke(dataIndex);
                branchName = GetBranchNameAtIndex?.Invoke(dataIndex) ?? "trunk";
                branchColor = GetBranchColorAtIndex?.Invoke(dataIndex) ?? "#FFFFFF";
                contextLabel = GetContextLabelAtIndex?.Invoke(dataIndex) ?? string.Empty;
                nodeType = GetNodeTypeAtIndex?.Invoke(dataIndex) ?? NodeType.Unknown;
                isBranchPoint = GetIsBranchPointAtIndex?.Invoke(dataIndex) ?? false;
                details = GetDetailsAtIndex?.Invoke(dataIndex) ?? default;
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogErrorToOutput(
                    $"[SVNVirtualList] Failed to get data for index {dataIndex}: {ex.Message}");
            }

            int capturedIndex = dataIndex;
            int capturedVersion = version;
            var capturedItem = item;

            item.OnHeightChanged = newHeight =>
            {
                if (!IsCurrentItemVersion(capturedItem, capturedIndex, capturedVersion))
                    return;

                SetItemHeight(capturedIndex, newHeight);
            };

            item.Setup(
                string.Empty,
                node,
                branchName,
                branchColor,
                _svnManager,
                contextLabel,
                nodeType,
                isBranchPoint,
                details,
                loadFullDetails: false);

            if (wasSelected)
                item.SetSelected(true);

            if (wasExpanded)
            {
                item.SetExpanded(true);
            }
            else
            {
                // Setup zawsze zwija item. Jeżeli pod tym indeksem została
                // wysokość po wcześniejszym rozwinięciu, usuń ją od razu,
                // zamiast pokazywać pustą przestrzeń do następnej klatki.
                // Zwinięty wiersz ma stałą wysokość, więc nie mierzymy
                // każdego itemu: tylko pierwsze 3 jako próbkę bazowej
                // wysokości, a potem korzystamy z cache per rewizja.
                long revision = node?.Revision ?? 0;

                bool hasMeasured = false;
                float collapsedHeight = _collapsedBaseHeight > 0f
                    ? _collapsedBaseHeight
                    : itemHeight;

                if (revision > 0 &&
                    _measuredHeights.TryGetValue(revision, out float cachedHeight))
                {
                    hasMeasured = true;
                    collapsedHeight = cachedHeight;
                }

                if (SetItemHeightInternal(dataIndex, collapsedHeight))
                    UpdateContentSize();

                if (!hasMeasured)
                {
                    bool baseSample = _collapsedBaseHeight <= 0f &&
                        _collapsedBaseSamplesQueued < 3;

                    if (measureEveryCollapsedItem || baseSample)
                    {
                        if (baseSample)
                            _collapsedBaseSamplesQueued++;

                        QueueMeasure(item, dataIndex, version, revision, baseSample);
                    }
                }
            }
        }

        private bool IsCurrentItemVersion(
            SVNGraphItem item,
            int dataIndex,
            int version)
        {
            if (item == null || dataIndex < 0 || dataIndex >= _totalItems)
                return false;

            if (!_itemVersions.TryGetValue(item, out int currentVersion) ||
                currentVersion != version)
            {
                return false;
            }

            return _activeByIndex.TryGetValue(dataIndex, out var activeItem) &&
                   activeItem == item;
        }

        private void QueueMeasure(
            SVNGraphItem item, int dataIndex, int version,
            long revision, bool isBaseSample)
        {
            _pendingMeasures.Add(new PendingMeasure
            {
                Item = item,
                DataIndex = dataIndex,
                Version = version,
                Revision = revision,
                IsBaseSample = isBaseSample
            });

            StartMeasureCoroutineIfNeeded();
        }

        private void StartMeasureCoroutineIfNeeded()
        {
            if (_measureCoroutine != null || _pendingMeasures.Count == 0)
                return;

            if (!gameObject.activeInHierarchy)
                return;

            _measureCoroutine = StartCoroutine(MeasurePendingItems());
        }

        private IEnumerator MeasurePendingItems()
        {
            yield return null;

            // Pomiary tez w budzecie czasu: maksymalnie 3 na klatke
            // i tylko dopoki miescimy sie w 1,5 ms. ForceRebuild
            // layoutu potrafi byc drogi przy ciezkim prefabie.
            var pending = new List<PendingMeasure>(3);
            var measureStopwatch = Stopwatch.StartNew();

            while (_pendingMeasures.Count > 0 && pending.Count < 3)
            {
                pending.Add(_pendingMeasures[0]);
                _pendingMeasures.RemoveAt(0);

                if (measureStopwatch.Elapsed.TotalMilliseconds >= 1.5d)
                    break;
            }

            _measureCoroutine = null;

            bool changedAny = false;
            bool measuredBaseSample = false;

            for (int i = 0; i < pending.Count; i++)
            {
                var entry = pending[i];

                if (!IsCurrentItemVersion(entry.Item, entry.DataIndex, entry.Version))
                    continue;

                if (entry.Item.IsExpanded)
                    continue;

                var rt = GetItemRectTransform(entry.Item);
                if (rt == null)
                    continue;

                LayoutRebuilder.ForceRebuildLayoutImmediate(rt);

                float height = LayoutUtility.GetPreferredHeight(rt);
                if (float.IsNaN(height) || float.IsInfinity(height) || height < 10f)
                    height = itemHeight;

                if (entry.Revision > 0)
                    _measuredHeights[entry.Revision] = height;

                if (entry.IsBaseSample)
                {
                    measuredBaseSample = true;
                    if (height > _collapsedBaseHeight)
                        _collapsedBaseHeight = height;
                }

                if (SetItemHeightInternal(entry.DataIndex, height))
                    changedAny = true;
            }

            if (measuredBaseSample && _collapsedBaseHeight > 0f &&
                !Mathf.Approximately(_collapsedBaseHeight, itemHeight) &&
                _heights != null)
            {
                // Bazowa wysokość różni się od itemHeight: popraw wszystkie
                // zwinięte wiersze jednym przebiegiem, raz na cały graf.
                for (int i = 0; i < _totalItems; i++)
                {
                    if (!_hasCustomHeight[i] ||
                        Mathf.Approximately(_heights[i], itemHeight))
                    {
                        _heights[i] = _collapsedBaseHeight;
                    }
                }

                BuildFenwick();
                changedAny = true;
            }

            if (changedAny)
            {
                UpdateContentSize();
                RepositionActiveItems();
                UpdateVisibleItems();
            }

            StartMeasureCoroutineIfNeeded();
        }

        #endregion

        #region Pool

        private SVNGraphItem GetFromPool()
        {
            EnsureInitialized();

            while (_pool.Count > 0)
            {
                var pooled = _pool.Pop();
                _pooledItems.Remove(pooled);

                if (pooled == null)
                    continue;

                if (pooled.transform.parent != content)
                    pooled.transform.SetParent(content, false);
                pooled.gameObject.SetActive(true);
                return pooled;
            }

            if (itemPrefab == null)
            {
                if (!_missingPrefabLogged)
                {
                    _missingPrefabLogged = true;
                    SVNLogBridge.LogErrorToOutput("[SVNVirtualList] itemPrefab is NULL.");
                }
                return null;
            }

            if (content == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVNVirtualList] content is NULL.");
                return null;
            }

            var item = CreateItemInstance();
            if (item == null)
                return null;

            item.gameObject.SetActive(true);
            return item;
        }

        private SVNGraphItem CreateItemInstance()
        {
            var go = Instantiate(itemPrefab, content);
            var item = go.GetComponent<SVNGraphItem>();

            if (item == null)
            {
                if (!_invalidPrefabLogged)
                {
                    _invalidPrefabLogged = true;
                    SVNLogBridge.LogErrorToOutput(
                        "[SVNVirtualList] itemPrefab has no SVNGraphItem component.");
                }
                Destroy(go);
                return null;
            }

            GetItemRectTransform(item);
            return item;
        }

        /// <summary>
        /// Buduje pulę prefabów w tle, po kilka na klatkę, zanim dane
        /// grafu będą gotowe. Dzięki temu pierwsze pokazanie rewizji
        /// nie instancjonuje wszystkich widocznych itemów w jednej klatce.
        /// </summary>
        public void PrewarmPool()
        {
            EnsureInitialized();
            StartPrewarmIfNeeded();
        }

        private int PrewarmTargetCount()
        {
            float viewportHeight = viewport != null ? viewport.rect.height : 0f;
            int visible = viewportHeight > 0f
                ? Mathf.CeilToInt(viewportHeight / Mathf.Max(1f, itemHeight))
                : 16;

            return Mathf.Clamp(visible + bufferCount * 2 + 2, 8, 48);
        }

        private void StartPrewarmIfNeeded()
        {
            if (_prewarmCoroutine != null || itemPrefab == null ||
                content == null || !gameObject.activeInHierarchy)
            {
                return;
            }

            if (_pool.Count + _activeItems.Count >= PrewarmTargetCount())
                return;

            _prewarmCoroutine = StartCoroutine(PrewarmPoolRoutine());
        }

        private IEnumerator PrewarmPoolRoutine()
        {
            while (gameObject.activeInHierarchy &&
                   itemPrefab != null && content != null &&
                   _pool.Count + _activeItems.Count < PrewarmTargetCount())
            {
                int batch = Mathf.Clamp(prewarmPerFrame, 1, 8);
                var stopwatch = Stopwatch.StartNew();

                for (int i = 0; i < batch; i++)
                {
                    if (_pool.Count + _activeItems.Count >= PrewarmTargetCount())
                        break;

                    // Jeden Instantiate ciezkiego prefaba potrafi zjesc
                    // cala klatke. Po pierwszym sprawdzamy budzet.
                    if (i > 0 && stopwatch.Elapsed.TotalMilliseconds >= 1.5d)
                        break;

                    var item = CreateItemInstance();
                    if (item == null)
                    {
                        _prewarmCoroutine = null;
                        yield break;
                    }

                    item.OnHeightChanged = null;
                    item.gameObject.SetActive(false);

                    if (_pooledItems.Add(item))
                        _pool.Push(item);
                }

                yield return null;
            }

            _prewarmCoroutine = null;
        }

        private void ReturnToPool(SVNGraphItem item)
        {
            if (item == null)
                return;

            if (_itemDataIndices.TryGetValue(item, out int dataIndex))
            {
                if (_activeByIndex.TryGetValue(dataIndex, out var activeItem) &&
                    activeItem == item)
                {
                    _activeByIndex.Remove(dataIndex);
                }

                _itemDataIndices.Remove(item);
            }

            if (_itemVersions.TryGetValue(item, out int version))
                _itemVersions[item] = version + 1;

            item.PrepareForPool();
            item.OnHeightChanged = null;
            item.gameObject.SetActive(false);

            if (content != null && item.transform.parent != content)
                item.transform.SetParent(content, false);

            if (_pooledItems.Add(item))
                _pool.Push(item);
        }

        private void ReturnAllActiveItemsToPool()
        {
            for (int i = _activeItems.Count - 1; i >= 0; i--)
            {
                if (_activeItems[i] != null)
                    ReturnToPool(_activeItems[i]);
            }

            _activeItems.Clear();
            _activeByIndex.Clear();
            _itemDataIndices.Clear();
        }

        private void DestroyActiveItems()
        {
            for (int i = 0; i < _activeItems.Count; i++)
            {
                var item = _activeItems[i];
                if (item == null)
                    continue;

                item.OnHeightChanged = null;
                _itemRectTransforms.Remove(item);
                _itemVersions.Remove(item);
                Destroy(item.gameObject);
            }

            _activeItems.Clear();
            _activeByIndex.Clear();
            _itemDataIndices.Clear();
        }

        private void DestroyPooledItems()
        {
            while (_pool.Count > 0)
            {
                var item = _pool.Pop();
                if (item == null)
                    continue;

                item.OnHeightChanged = null;
                _itemRectTransforms.Remove(item);
                _itemVersions.Remove(item);
                Destroy(item.gameObject);
            }

            _pooledItems.Clear();
        }

        private RectTransform GetItemRectTransform(SVNGraphItem item)
        {
            if (item == null)
                return null;

            if (_itemRectTransforms.TryGetValue(item, out var rt) && rt != null)
                return rt;

            rt = item.GetComponent<RectTransform>();
            if (rt != null)
                _itemRectTransforms[item] = rt;

            return rt;
        }

        #endregion
    }
}