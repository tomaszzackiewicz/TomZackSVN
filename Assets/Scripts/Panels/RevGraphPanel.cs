using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class RevGraphPanel : MonoBehaviour
{
    [SerializeField] private TMP_InputField branchFilterInput;

    [SerializeField, Tooltip("Max revisions fetched for the graph (0 = unlimited, not recommended for huge repos).")]
    private int maxRevisions = 2000;

    [SerializeField, Tooltip("Revisions per background chunk when fetching changed paths (--verbose).")]
    private int verboseChunkSize = 200;

    private SVNUI _svnUI;
    private SVNManager _svnManager;
    private SVNRevGraph _graphModule;

    private Coroutine _debounceCoroutine;
    private Coroutine _stateSyncCoroutine;
    private CancellationTokenSource _loadCts;

    private bool _graphLoaded;
    private bool _isDestroyed;
    private bool _filterListenerAttached;
    private bool _scrollListenerAttached;
    private int _sessionVersion;
    private int _loadVersion;
    private int _filterVersion;

    private string _loadedWorkingDir;
    private string _currentFilter = string.Empty;
    private string _renderedFilter;

    private List<SVNRevisionNode> _allNodes;
    private GraphData _allGraphData;
    private Dictionary<long, string> _branchSearchByRevision =
        new Dictionary<long, string>();

    // Rewizje, dla których ścieżki (--verbose) są już pobrane.
    // Graf pokazuje się najpierw bez ścieżek, a te dochodzą paczkami.
    private readonly HashSet<long> _pathsLoadedRevisions = new HashSet<long>();
    private bool _pathsFullyLoaded;
    private string _pathsCacheDirectory;

    // Selekcja jest trzymana po numerze rewizji, nie po SVNGraphItem.
    // Itemy są recyklingowane przez VirtualListę, więc trzymanie referencji
    // do itemu zaznaczało po scrollu zupełnie inną rewizję.
    private readonly HashSet<long> _selectedRevisions = new HashSet<long>();

    private ScrollRect _graphScrollRect;
    private SVNVirtualList _graphVirtualList;

    private void Awake()
    {
        _isDestroyed = false;
        _pathsCacheDirectory = Application.persistentDataPath;
        EnsureBound();
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        AttachFilterListener();
        AttachScrollListener();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        int version = Interlocked.Increment(ref _sessionVersion);

        if (SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        AttachFilterListener();
        AttachScrollListener();

        _ = OnEnableAsync(version);
    }

    private async Task OnEnableAsync(int version)
    {
        try
        {
            if (!CanLoadGraph())
            {
                if (_svnManager != null && _svnManager.IsProcessing)
                {
                    LogLineSafe($"<color={SVNColors.Warning}>[Graph]</color> Waiting for project initialization...");

                    while (_svnManager != null &&
                           _svnManager.IsProcessing &&
                           IsSessionActiveOnMainThread(version))
                    {
                        await Task.Delay(100);
                    }
                }

                if (!IsSessionActiveOnMainThread(version))
                    return;

                if (!CanLoadGraph())
                {
                    LogLineSafe($"<color={SVNColors.Warning}>Please select a project first.</color>");
                    return;
                }
            }

            if (!IsSessionActiveOnMainThread(version))
                return;

            if (HasWorkingDirChanged())
                ClearLoadedGraphData(clearSelection: true);

            if (_graphLoaded)
            {
                if (!string.Equals(_renderedFilter, _currentFilter, StringComparison.Ordinal))
                    _ = ApplyFilterAsync(_currentFilter, logResult: false);
                else
                    ScheduleVisibleStateSync();

                // Panel mógł zostać zamknięty w trakcie pobierania ścieżek.
                if (!_pathsFullyLoaded && _allNodes != null && _allNodes.Count > 0)
                    _ = ResumePathsLoadingAsync(version);

                return;
            }

            LogLineSafe($"<color={SVNColors.Warning}>[Graph]</color> Loading revision structure...");
            await LoadGraphAsync(version);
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
        Interlocked.Increment(ref _sessionVersion);
        StopPanelCoroutines();
        CancelLoading();
    }

    private void OnApplicationQuit()
    {
        // Bez czekania na cokolwiek: anulujemy pobieranie paczek
        // i coroutine'y. Reszte (zabicie procesow svn/ssh i koniec
        // procesu) robi SVNForceShutdown.
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        Interlocked.Increment(ref _loadVersion);
        Interlocked.Increment(ref _filterVersion);

        StopPanelCoroutines();
        CancelLoading();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        Interlocked.Increment(ref _loadVersion);
        Interlocked.Increment(ref _filterVersion);

        StopPanelCoroutines();
        CancelLoading();
        DetachFilterListener();
        DetachScrollListener();

        if (_graphVirtualList != null)
        {
            _graphVirtualList.OnVisibleItemsConfigured -= ScheduleVisibleStateSync;
            _graphVirtualList = null;
        }

        _selectedRevisions.Clear();
        _allNodes = null;
        _allGraphData = null;
        _branchSearchByRevision.Clear();
        _loadedWorkingDir = null;
        _renderedFilter = null;
        _svnUI = null;
        _svnManager = null;
        _graphModule = null;
    }

    private void EnsureBound()
    {
        var manager = SVNManager.Instance;

        if (_svnManager != manager)
        {
            bool hadManager = _svnManager != null;
            _svnManager = manager;
            _graphModule = null;

            if (hadManager)
            {
                _graphLoaded = false;
                _renderedFilter = null;
            }
        }

        if (_svnUI == null)
            _svnUI = SVNUI.Instance;

        if (_graphModule == null && _svnManager != null)
            _graphModule = _svnManager.GetModule<SVNRevGraph>();
    }

    private void AttachFilterListener()
    {
        if (_filterListenerAttached || branchFilterInput == null)
            return;

        branchFilterInput.onValueChanged.AddListener(OnFilterChanged);
        _filterListenerAttached = true;
    }

    private void DetachFilterListener()
    {
        if (!_filterListenerAttached)
            return;

        if (branchFilterInput != null)
        {
            try { branchFilterInput.onValueChanged.RemoveListener(OnFilterChanged); }
            catch { }
        }

        _filterListenerAttached = false;
    }

    private void AttachScrollListener()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        var virtualList = GetComponentInChildren<SVNVirtualList>(true);
        if (virtualList == null)
            return;

        // Wiersze konfigurują się stopniowo, po kilka na klatkę.
        // Po każdej paczce nakładamy selekcję i highlight na nowe wiersze.
        if (_graphVirtualList != virtualList)
        {
            if (_graphVirtualList != null)
                _graphVirtualList.OnVisibleItemsConfigured -= ScheduleVisibleStateSync;

            _graphVirtualList = virtualList;
            _graphVirtualList.OnVisibleItemsConfigured += ScheduleVisibleStateSync;
        }

        var scrollRect = virtualList.GetComponentInParent<ScrollRect>();
        if (scrollRect == null)
            scrollRect = virtualList.GetComponent<ScrollRect>();

        if (scrollRect == null)
            return;

        if (_graphScrollRect == scrollRect && _scrollListenerAttached)
            return;

        DetachScrollListener();

        _graphScrollRect = scrollRect;
        _graphScrollRect.onValueChanged.AddListener(OnGraphScrollChanged);
        _scrollListenerAttached = true;
    }

    private void DetachScrollListener()
    {
        if (_scrollListenerAttached && _graphScrollRect != null)
        {
            try { _graphScrollRect.onValueChanged.RemoveListener(OnGraphScrollChanged); }
            catch { }
        }

        _scrollListenerAttached = false;
        _graphScrollRect = null;
    }

    private void OnGraphScrollChanged(Vector2 position)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !isActiveAndEnabled)
            return;

        // VirtualLista recyklinguje itemy w tym samym evencie scrolla.
        // Synchronizację selekcji i highlightu robimy w następnej klatce,
        // kiedy aktywne itemy mają już nowe rewizje.
        ScheduleVisibleStateSync();
    }

    private void ScheduleVisibleStateSync()
    {
        if (_stateSyncCoroutine != null ||
            _isDestroyed ||
            SVNLogBridge.IsShuttingDown ||
            !gameObject.activeInHierarchy)
        {
            return;
        }

        _stateSyncCoroutine = StartCoroutine(SyncVisibleStateNextFrame());
    }

    private IEnumerator SyncVisibleStateNextFrame()
    {
        yield return null;
        _stateSyncCoroutine = null;

        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !isActiveAndEnabled)
            yield break;

        SyncVisibleItemState();
    }

    private void SyncVisibleItemState()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || _graphModule == null)
            return;

        var items = _graphModule.InstantiatedItems;
        if (items == null)
            return;

        string desiredFilter = string.IsNullOrEmpty(_currentFilter)
            ? null
            : _currentFilter;

        for (int i = 0; i < items.Count; i++)
        {
            var itemGo = items[i];
            if (itemGo == null ||
                !itemGo.TryGetComponent<SVNGraphItem>(out var item) ||
                item == null)
            {
                continue;
            }

            bool desiredSelected = _selectedRevisions.Contains(item.GetRevision());
            if (item.IsSelected != desiredSelected)
                item.SetSelected(desiredSelected);

            if (!string.Equals(item.CurrentFilter, desiredFilter, StringComparison.Ordinal))
                item.ApplyHighlight(desiredFilter);
        }
    }

    private void StopPanelCoroutines()
    {
        if (_debounceCoroutine != null)
        {
            try { StopCoroutine(_debounceCoroutine); }
            catch { }
            _debounceCoroutine = null;
        }

        if (_stateSyncCoroutine != null)
        {
            try { StopCoroutine(_stateSyncCoroutine); }
            catch { }
            _stateSyncCoroutine = null;
        }
    }

    public void OnFilterChanged(string filterText)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !isActiveAndEnabled)
            return;

        if (_debounceCoroutine != null)
        {
            try { StopCoroutine(_debounceCoroutine); }
            catch { }
        }

        _debounceCoroutine = StartCoroutine(
            ApplyFilterAfterDelay(filterText ?? string.Empty));
    }

    private IEnumerator ApplyFilterAfterDelay(string filterText)
    {
        yield return new WaitForSeconds(0.3f);
        _debounceCoroutine = null;

        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !isActiveAndEnabled)
            yield break;

        _ = ApplyFilterAsync(filterText, logResult: true);
    }

    private async Task ApplyFilterAsync(string filterText, bool logResult, bool preserveState = false)
    {
        string safeFilter = (filterText ?? string.Empty).Trim();
        _currentFilter = safeFilter;

        int version = Interlocked.Increment(ref _filterVersion);

        EnsureBound();

        if (_graphModule == null || _allNodes == null || _allGraphData == null)
        {
            if (logResult)
            {
                LogLineSafe(
                    $"<color={SVNColors.Warning}>[Graph Filter]</color> Graph is not yet loaded.");
            }

            return;
        }

        try
        {
            List<SVNRevisionNode> filtered;

            if (safeFilter.Length == 0)
            {
                filtered = new List<SVNRevisionNode>(_allNodes);
            }
            else
            {
                var nodesSnapshot = _allNodes;
                var branchSearchSnapshot = _branchSearchByRevision;

                // Filtrowanie idzie po danych, nie po aktywnych GameObjectach.
                // Dzięki temu scroll, wysokość contentu i recykling itemów
                // działają na przefiltrowanej liście, a nie na wyłączonych
                // obiektach, które VirtualLista i tak zaraz użyje ponownie.
                filtered = await Task.Run(() =>
                    BuildFilteredNodes(nodesSnapshot, branchSearchSnapshot, safeFilter));
            }

            if (version != _filterVersion ||
                _isDestroyed ||
                SVNLogBridge.IsShuttingDown ||
                !isActiveAndEnabled)
            {
                return;
            }

            int matchedCount = RenderFilteredNodes(filtered, preserveState);

            if (logResult)
            {
                LogLineSafe(
                    $"<color={SVNColors.Warning}>[Graph Filter]</color> " +
                    $"Found {matchedCount}/{_allNodes.Count} matching \"{EscapeLogText(safeFilter)}\".");
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
    }

    private int RenderFilteredNodes(List<SVNRevisionNode> filtered, bool preserveState = false)
    {
        if (_graphModule == null)
            return 0;

        if (filtered == null || filtered.Count == 0)
            _graphModule.ClearGraph();
        else
            _graphModule.RenderGraphWithData(_allGraphData, filtered, preserveState);

        _renderedFilter = _currentFilter;

        AttachScrollListener();
        SyncVisibleItemState();
        ScheduleVisibleStateSync();

        return filtered?.Count ?? 0;
    }

    private static List<SVNRevisionNode> BuildFilteredNodes(
        List<SVNRevisionNode> nodes,
        Dictionary<long, string> branchSearchByRevision,
        string filter)
    {
        var result = new List<SVNRevisionNode>(nodes.Count);

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (MatchesFilter(node, branchSearchByRevision, filter))
                result.Add(node);
        }

        return result;
    }

    private static bool MatchesFilter(
        SVNRevisionNode node,
        Dictionary<long, string> branchSearchByRevision,
        string filter)
    {
        if (node == null || string.IsNullOrEmpty(filter))
            return node != null;

        if (branchSearchByRevision != null &&
            branchSearchByRevision.TryGetValue(node.Revision, out var branchSearchText) &&
            ContainsIgnoreCase(branchSearchText, filter))
        {
            return true;
        }

        if (ContainsIgnoreCase(node.Author, filter) ||
            ContainsIgnoreCase(node.Message, filter) ||
            ContainsIgnoreCase(node.Date, filter) ||
            ContainsIgnoreCase(node.CopyFromPath, filter))
        {
            return true;
        }

        if (filter.Length <= 12 &&
            (char.IsDigit(filter[0]) || filter[0] == 'r' || filter[0] == 'R'))
        {
            string revisionText = "r" + node.Revision.ToString(CultureInfo.InvariantCulture);
            if (revisionText.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        var paths = node.ChangedPaths;
        if (paths == null)
            return false;

        for (int i = 0; i < paths.Count; i++)
        {
            if (ContainsIgnoreCase(paths[i], filter))
                return true;
        }

        return false;
    }

    private static bool ContainsIgnoreCase(string text, string filter)
    {
        return !string.IsNullOrEmpty(text) &&
               text.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public Task LoadGraphAsync() => LoadGraphAsync(_sessionVersion);

    private async Task LoadGraphAsync(int expectedVersion)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int loadId = Interlocked.Increment(ref _loadVersion);
        Interlocked.Increment(ref _filterVersion);
        CancelLoading();

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        CancellationToken token = cts.Token;

        try
        {
            EnsureBound();

            if (!CanLoadGraph())
            {
                LogLineSafe($"<color={SVNColors.Warning}>Please select a project first.</color>");

                if (loadId == _loadVersion)
                    _graphLoaded = false;

                return;
            }

            var manager = _svnManager;
            string workingDir = manager.WorkingDir;
            string cacheKeySource = workingDir + "|" + (manager.RepositoryUrl ?? string.Empty);
            var graphModule = _graphModule;

            if (graphModule == null)
            {
                LogErrorSafe("Module SVNRevGraph not found in SVNManager!");

                if (loadId == _loadVersion)
                    _graphLoaded = false;

                return;
            }

            bool workingDirChanged =
                _loadedWorkingDir != null &&
                !string.Equals(workingDir, _loadedWorkingDir, StringComparison.Ordinal);

            if (workingDirChanged)
                ClearLoadedGraphData(clearSelection: true);

            _pathsFullyLoaded = false;
            lock (_pathsLoadedRevisions)
                _pathsLoadedRevisions.Clear();

            List<SVNRevisionNode> nodes =
                await FetchLogStructureAsync(workingDir, token).ConfigureAwait(false);

            if (token.IsCancellationRequested ||
                loadId != _loadVersion ||
                !IsSessionCurrent(expectedVersion))
            {
                return;
            }

            if (nodes == null || nodes.Count == 0)
            {
                LogErrorToOutputSafe("[SVN] No revisions returned by svn log.");

                if (loadId == _loadVersion && IsSessionCurrent(expectedVersion))
                    _graphLoaded = false;

                return;
            }

            nodes = DeduplicateAndSortDescending(nodes);

            // Ścieżki z cache dyskowego: rewizje są niezmienne, więc
            // to, co pobraliśmy kiedyś, nie musi iść drugi raz przez sieć.
            int cachedCount = await LoadPathsCacheAsync(cacheKeySource, nodes, token)
                .ConfigureAwait(false);

            if (cachedCount > 0)
            {
                LogLineSafe(
                    $"<color={SVNColors.Warning}>[Graph]</color> " +
                    $"Changed paths from disk cache: {cachedCount}/{nodes.Count} revisions.");
            }

            GraphData graphData = await Task.Run(
                () => SVNGraphRenderer.AnalyzeBranches(nodes),
                token).ConfigureAwait(false);

            if (token.IsCancellationRequested ||
                loadId != _loadVersion ||
                !IsSessionCurrent(expectedVersion))
            {
                return;
            }

            if (graphData == null)
            {
                LogErrorToOutputSafe("[SVN] Failed to analyze branches.");

                if (loadId == _loadVersion && IsSessionCurrent(expectedVersion))
                    _graphLoaded = false;

                return;
            }

            var branchSearchByRevision = BuildBranchSearchIndex(graphData);

            var tcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                try
                {
                    if (token.IsCancellationRequested ||
                        loadId != _loadVersion ||
                        !IsSessionActiveOnMainThread(expectedVersion))
                    {
                        tcs.SetResult(false);
                        return;
                    }

                    _allNodes = nodes;
                    _allGraphData = graphData;
                    _branchSearchByRevision = branchSearchByRevision;
                    _loadedWorkingDir = workingDir;
                    _graphModule = graphModule;

                    PruneSelectedRevisions(nodes);

                    if (string.IsNullOrEmpty(_currentFilter))
                        RenderFilteredNodes(new List<SVNRevisionNode>(_allNodes));
                    else
                        _ = ApplyFilterAsync(_currentFilter, logResult: false);

                    LogLineSafe(
                        $"<color={SVNColors.StatusAdded}>Graph structure loaded successfully. " +
                        $"{nodes.Count} revisions.</color>");

                    tcs.SetResult(true);
                }
                catch (Exception ex)
                {
                    LogErrorSafe($"[SVN Graph Render Error] {ex.Message}");
                    tcs.SetResult(false);
                }
            });

            bool rendered = await tcs.Task.ConfigureAwait(false);

            if (loadId == _loadVersion && IsSessionCurrent(expectedVersion))
                _graphLoaded = rendered;

            if (!rendered)
                return;

            // Graf jest już widoczny. Ścieżki (--verbose) dochodzą
            // paczkami w tle, od najnowszych rewizji.
            LogLineSafe(
                $"<color={SVNColors.Warning}>[Graph]</color> Graph visible. " +
                $"Loading changed paths in background...");

            await LoadChangedPathsInChunksAsync(
                workingDir, cacheKeySource, nodes, loadId, expectedVersion, token,
                cacheAlreadyApplied: true)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (loadId == _loadVersion && IsSessionCurrent(expectedVersion))
            {
                // Anulowanie w trakcie pobierania ścieżek nie kasuje
                // grafu, który jest już na ekranie.
                _graphLoaded = _allNodes != null && _allNodes.Count > 0;
                LogLineSafe($"<color={SVNColors.Warning}>[Graph] Loading cancelled.</color>");
            }
        }
        catch (Exception ex)
        {
            if (loadId == _loadVersion && IsSessionCurrent(expectedVersion))
            {
                _graphLoaded = _allNodes != null && _allNodes.Count > 0;
                LogErrorSafe($"[SVN Graph Error] {ex.Message}");
            }
        }
        finally
        {
            if (_loadCts == cts)
                _loadCts = null;

            cts.Dispose();
        }
    }

    public async void Button_RefreshGraph()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        try
        {
            EnsureBound();
            LogLineSafe($"<color={SVNColors.Warning}>[Graph]</color> Refreshing graph...");
            await LoadGraphAsync(_sessionVersion);
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
    }

    public void Button_CollapseAll()
    {
        EnsureBound();
        _graphModule?.CollapseAll();
    }

    public void Button_ExpandAll()
    {
        EnsureBound();
        _graphModule?.ExpandAll();
    }

    public void Button_ExportHistoryToTxt()
    {
        EnsureBound();
        _graphModule?.ExportHistoryToTxt();
    }

    private bool CanLoadGraph()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return false;

        EnsureBound();
        return _svnManager != null &&
               !string.IsNullOrEmpty(_svnManager.WorkingDir);
    }

    private bool HasWorkingDirChanged()
    {
        return _svnManager != null &&
               _loadedWorkingDir != null &&
               !string.Equals(
                   _svnManager.WorkingDir,
                   _loadedWorkingDir,
                   StringComparison.Ordinal);
    }

    private void ClearLoadedGraphData(bool clearSelection)
    {
        _graphLoaded = false;
        _pathsFullyLoaded = false;
        lock (_pathsLoadedRevisions)
            _pathsLoadedRevisions.Clear();
        _allNodes = null;
        _allGraphData = null;
        _branchSearchByRevision.Clear();
        _renderedFilter = null;

        if (clearSelection)
            _selectedRevisions.Clear();

        EnsureBound();
        _graphModule?.ClearGraph();
    }

    private void CancelLoading()
    {
        CancellationTokenSource cts = _loadCts;
        if (cts == null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch { }
    }

    // Faza 1: sam szkielet rewizji, BEZ --verbose.
    // --verbose dokłada wszystkie zmienione ścieżki każdej rewizji
    // i to on blokował pokazanie okna na długo. Ścieżki pobieramy
    // potem paczkami w LoadChangedPathsInChunksAsync.
    private async Task<List<SVNRevisionNode>> FetchLogStructureAsync(
        string workingDir,
        CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(workingDir))
            return new List<SVNRevisionNode>();

        string limitArg = maxRevisions > 0 ? $" -l {maxRevisions}" : string.Empty;

        return await FetchLogAsync(
                workingDir,
                $"log --xml -r HEAD:1{limitArg} ^/",
                token)
            .ConfigureAwait(false);
    }

    private async Task<List<SVNRevisionNode>> FetchLogAsync(
        string workingDir,
        string arguments,
        CancellationToken token)
    {
        var stopwatch = Stopwatch.StartNew();

        string xmlOutput = await SvnRunner.RunAsync(
                arguments,
                workingDir,
                token: token)
            .ConfigureAwait(false);

        long fetchMs = stopwatch.ElapsedMilliseconds;

        if (string.IsNullOrEmpty(xmlOutput))
            return new List<SVNRevisionNode>();

        try
        {
            var nodes = await Task.Run(() =>
            {
                var parsed = new List<SVNRevisionNode>();
                ParseLogXmlStream(xmlOutput, parsed, token);
                return parsed;
            }, token).ConfigureAwait(false);

            LogLineSafe(
                $"<color={SVNColors.Warning}>[Graph]</color> {arguments} -> " +
                $"{nodes.Count} revisions, XML {xmlOutput.Length / 1024} KB, " +
                $"svn {fetchMs}ms, total {stopwatch.ElapsedMilliseconds}ms.");

            return nodes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            LogErrorToOutputSafe($"[SVN] Failed to parse log XML: {ex.Message}");
            return new List<SVNRevisionNode>();
        }
    }

    private async Task ResumePathsLoadingAsync(int expectedVersion)
    {
        int loadId = Interlocked.Increment(ref _loadVersion);
        CancelLoading();

        var cts = new CancellationTokenSource();
        _loadCts = cts;

        try
        {
            EnsureBound();

            if (_allNodes == null || string.IsNullOrEmpty(_loadedWorkingDir))
                return;

            string cacheKeySource = _loadedWorkingDir + "|" +
                (_svnManager?.RepositoryUrl ?? string.Empty);

            await LoadChangedPathsInChunksAsync(
                    _loadedWorkingDir, cacheKeySource, _allNodes, loadId, expectedVersion, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogErrorSafe($"[SVN Graph Paths Error] {ex.Message}");
        }
        finally
        {
            if (_loadCts == cts)
                _loadCts = null;

            cts.Dispose();
        }
    }

    // Faza 2: ścieżki paczkami, od najnowszych rewizji.
    // Po każdej paczce graf odświeża się bez resetowania scrolla,
    // więc branche, liczniki i listy plików uzupełniają się na żywo.
    // Wielkość paczki dopasowuje się do czasu pobrania: szybkie
    // paczki rosną (mniej połączeń SSH), wolne maleją.
    private async Task LoadChangedPathsInChunksAsync(
        string workingDir,
        string cacheKeySource,
        List<SVNRevisionNode> nodes,
        int loadId,
        int expectedVersion,
        CancellationToken token,
        bool cacheAlreadyApplied = false)
    {
        if (nodes == null || nodes.Count == 0)
            return;

        if (!cacheAlreadyApplied)
        {
            int cachedCount = await LoadPathsCacheAsync(cacheKeySource, nodes, token)
                .ConfigureAwait(false);

            if (cachedCount > 0)
            {
                LogLineSafe(
                    $"<color={SVNColors.Warning}>[Graph]</color> " +
                    $"Changed paths from disk cache: {cachedCount}/{nodes.Count} revisions.");

                if (!await AnalyzeAndRenderAsync(nodes, loadId, expectedVersion, token)
                        .ConfigureAwait(false))
                {
                    return;
                }
            }
        }

        var byRevision = new Dictionary<long, SVNRevisionNode>(nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] != null)
                byRevision[nodes[i].Revision] = nodes[i];
        }

        int chunkSize = Math.Max(25, verboseChunkSize);
        int chunksSinceSave = 0;
        bool cacheDirty = false;

        try
        {
            int start = 0;
            while (start < nodes.Count)
            {
                token.ThrowIfCancellationRequested();

                if (loadId != _loadVersion || !IsSessionCurrent(expectedVersion))
                    return;

                int endExclusive = Math.Min(start + chunkSize, nodes.Count);

                bool allLoaded = true;
                lock (_pathsLoadedRevisions)
                {
                    for (int i = start; i < endExclusive; i++)
                    {
                        if (!_pathsLoadedRevisions.Contains(nodes[i].Revision))
                        {
                            allLoaded = false;
                            break;
                        }
                    }
                }

                if (allLoaded)
                {
                    start = endExclusive;
                    continue;
                }

                long newest = nodes[start].Revision;
                long oldest = nodes[endExclusive - 1].Revision;

                var chunkWatch = Stopwatch.StartNew();

                List<SVNRevisionNode> parsed = await FetchLogAsync(
                        workingDir,
                        $"log --xml --verbose -r {newest}:{oldest} ^/",
                        token)
                    .ConfigureAwait(false);

                long chunkMs = chunkWatch.ElapsedMilliseconds;

                for (int i = 0; i < parsed.Count; i++)
                {
                    var source = parsed[i];
                    if (source == null ||
                        !byRevision.TryGetValue(source.Revision, out var target))
                    {
                        continue;
                    }

                    target.ChangedPaths = source.ChangedPaths ?? new List<string>();
                    target.CopyFromPath = source.CopyFromPath;
                    target.CopyFromRev = source.CopyFromRev;
                    target.HasMergeInfoChange = source.HasMergeInfoChange;

                    lock (_pathsLoadedRevisions)
                        _pathsLoadedRevisions.Add(source.Revision);
                }

                cacheDirty = true;
                start = endExclusive;

                // Adaptacja paczki do realnego czasu pobrania.
                if (chunkMs < 2500 && chunkSize < 800)
                    chunkSize = Math.Min(800, chunkSize * 2);
                else if (chunkMs > 10000 && chunkSize > 50)
                    chunkSize = Math.Max(50, chunkSize / 2);

                int loadedCount;
                lock (_pathsLoadedRevisions)
                    loadedCount = _pathsLoadedRevisions.Count;

                LogLineSafe(
                    $"<color={SVNColors.Warning}>[Graph]</color> " +
                    $"Changed paths loaded for {loadedCount}/{nodes.Count} revisions " +
                    $"(chunk {chunkMs}ms, next chunk size {chunkSize}).");

                if (++chunksSinceSave >= 3)
                {
                    chunksSinceSave = 0;
                    await SavePathsCacheAsync(cacheKeySource, nodes).ConfigureAwait(false);
                    cacheDirty = false;
                }

                if (!await AnalyzeAndRenderAsync(nodes, loadId, expectedVersion, token)
                        .ConfigureAwait(false))
                {
                    return;
                }

                // Krótka przerwa, żeby inne operacje SVN i UI mogły odetchnąć.
                await Task.Delay(30, token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (cacheDirty)
                await SavePathsCacheAsync(cacheKeySource, nodes).ConfigureAwait(false);
        }

        lock (_pathsLoadedRevisions)
            _pathsFullyLoaded = _pathsLoadedRevisions.Count >= nodes.Count;

        if (_pathsFullyLoaded)
        {
            LogLineSafe(
                $"<color={SVNColors.StatusAdded}>[Graph] Changed paths fully loaded " +
                $"for {nodes.Count} revisions.</color>");
        }
    }

    private async Task<bool> AnalyzeAndRenderAsync(
        List<SVNRevisionNode> nodes,
        int loadId,
        int expectedVersion,
        CancellationToken token)
    {
        GraphData graphData = await Task.Run(
            () => SVNGraphRenderer.AnalyzeBranches(nodes),
            token).ConfigureAwait(false);

        if (graphData == null)
            return true;

        var branchSearchByRevision = BuildBranchSearchIndex(graphData);

        return await RunOnMainThreadAsync(() =>
        {
            if (token.IsCancellationRequested ||
                loadId != _loadVersion ||
                !IsSessionActiveOnMainThread(expectedVersion))
            {
                return false;
            }

            _allGraphData = graphData;
            _branchSearchByRevision = branchSearchByRevision;

            if (string.IsNullOrEmpty(_currentFilter))
                RenderFilteredNodes(new List<SVNRevisionNode>(_allNodes), preserveState: true);
            else
                _ = ApplyFilterAsync(_currentFilter, logResult: false, preserveState: true);

            return true;
        }).ConfigureAwait(false);
    }

    private string GetPathsCacheFilePath(string cacheKeySource)
    {
        if (string.IsNullOrEmpty(_pathsCacheDirectory) ||
            string.IsNullOrEmpty(cacheKeySource))
        {
            return null;
        }

        using (var sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(
                Encoding.UTF8.GetBytes(cacheKeySource.ToLowerInvariant()));

            string hex = BitConverter.ToString(hash)
                .Replace("-", string.Empty)
                .Substring(0, 16)
                .ToLowerInvariant();

            return Path.Combine(_pathsCacheDirectory, "svn_graph_paths_" + hex + ".bin");
        }
    }

    private async Task<int> LoadPathsCacheAsync(
        string cacheKeySource,
        List<SVNRevisionNode> nodes,
        CancellationToken token)
    {
        string filePath = GetPathsCacheFilePath(cacheKeySource);
        if (filePath == null || nodes == null || nodes.Count == 0)
            return 0;

        try
        {
            return await Task.Run(() =>
            {
                if (!File.Exists(filePath))
                    return 0;

                var byRevision = new Dictionary<long, SVNRevisionNode>(nodes.Count);
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (nodes[i] != null)
                        byRevision[nodes[i].Revision] = nodes[i];
                }

                int applied = 0;

                using (var stream = new FileStream(
                           filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadInt32() != 0x53564E47) // 'SVNG'
                        return 0;

                    if (reader.ReadInt32() != 1) // wersja formatu
                        return 0;

                    int count = reader.ReadInt32();

                    for (int i = 0; i < count; i++)
                    {
                        if (token.IsCancellationRequested)
                            break;

                        long revision = reader.ReadInt64();
                        long copyFromRev = reader.ReadInt64();
                        bool hasMergeInfoChange = reader.ReadBoolean();
                        string copyFromPath = reader.ReadString();

                        int pathCount = reader.ReadInt32();
                        var paths = new List<string>(Math.Max(0, pathCount));
                        for (int j = 0; j < pathCount; j++)
                            paths.Add(reader.ReadString());

                        if (!byRevision.TryGetValue(revision, out var target))
                            continue;

                        target.ChangedPaths = paths;
                        target.CopyFromPath =
                            string.IsNullOrEmpty(copyFromPath) ? null : copyFromPath;
                        target.CopyFromRev = copyFromRev;
                        target.HasMergeInfoChange = hasMergeInfoChange;

                        lock (_pathsLoadedRevisions)
                            _pathsLoadedRevisions.Add(revision);

                        applied++;
                    }
                }

                return applied;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogErrorSafe($"[SVN Graph Cache] Failed to load paths cache: {ex.Message}");
            return 0;
        }
    }

    private async Task SavePathsCacheAsync(
        string cacheKeySource,
        List<SVNRevisionNode> nodes)
    {
        string filePath = GetPathsCacheFilePath(cacheKeySource);
        if (filePath == null || nodes == null || nodes.Count == 0)
            return;

        try
        {
            await Task.Run(() =>
            {
                var loaded = new List<SVNRevisionNode>();

                lock (_pathsLoadedRevisions)
                {
                    for (int i = 0; i < nodes.Count; i++)
                    {
                        if (nodes[i] != null &&
                            _pathsLoadedRevisions.Contains(nodes[i].Revision))
                        {
                            loaded.Add(nodes[i]);
                        }
                    }
                }

                string tempPath = filePath + ".tmp";

                using (var stream = new FileStream(
                           tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(0x53564E47); // 'SVNG'
                    writer.Write(1); // wersja formatu
                    writer.Write(loaded.Count);

                    for (int i = 0; i < loaded.Count; i++)
                    {
                        var node = loaded[i];
                        var paths = node.ChangedPaths ?? new List<string>();

                        writer.Write(node.Revision);
                        writer.Write(node.CopyFromRev);
                        writer.Write(node.HasMergeInfoChange);
                        writer.Write(node.CopyFromPath ?? string.Empty);
                        writer.Write(paths.Count);

                        for (int j = 0; j < paths.Count; j++)
                            writer.Write(paths[j] ?? string.Empty);
                    }
                }

                if (File.Exists(filePath))
                    File.Delete(filePath);

                File.Move(tempPath, filePath);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogErrorSafe($"[SVN Graph Cache] Failed to save paths cache: {ex.Message}");
        }
    }

    private static Task<bool> RunOnMainThreadAsync(Func<bool> action)
    {
        var tcs = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                LogErrorSafe($"[SVN Graph Render Error] {ex.Message}");
                tcs.SetResult(false);
            }
        });

        return tcs.Task;
    }

    private static List<SVNRevisionNode> DeduplicateAndSortDescending(
        List<SVNRevisionNode> nodes)
    {
        var bestByRevision = new Dictionary<long, SVNRevisionNode>(nodes.Count);

        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node == null)
                continue;

            if (!bestByRevision.TryGetValue(node.Revision, out var existing) ||
                GetNodeRichness(node) > GetNodeRichness(existing))
            {
                bestByRevision[node.Revision] = node;
            }
        }

        var result = new List<SVNRevisionNode>(bestByRevision.Values);
        result.Sort((a, b) => b.Revision.CompareTo(a.Revision));
        return result;
    }

    private static int GetNodeRichness(SVNRevisionNode node)
    {
        if (node == null)
            return -1;

        int score = node.ChangedPaths?.Count ?? 0;
        if (!string.IsNullOrEmpty(node.Message)) score += 2;
        if (!string.IsNullOrEmpty(node.Author)) score += 1;
        if (!string.IsNullOrEmpty(node.CopyFromPath)) score += 1;
        if (node.HasMergeInfoChange) score += 1;
        return score;
    }

    private static Dictionary<long, string> BuildBranchSearchIndex(GraphData graphData)
    {
        var result = new Dictionary<long, string>();

        if (graphData?.NodeDetails == null)
            return result;

        foreach (var pair in graphData.NodeDetails)
        {
            var details = pair.Value;

            result[pair.Key] = string.Concat(
                details.BranchName ?? string.Empty, " ",
                details.MergeSource ?? string.Empty, " ",
                details.ParentBranch ?? string.Empty, " ",
                details.CopyFromPath ?? string.Empty);
        }

        return result;
    }

    private void PruneSelectedRevisions(List<SVNRevisionNode> nodes)
    {
        if (_selectedRevisions.Count == 0 || nodes == null)
            return;

        var existing = new HashSet<long>();

        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] != null)
                existing.Add(nodes[i].Revision);
        }

        _selectedRevisions.IntersectWith(existing);
    }

    private static XmlReaderSettings CreateSafeXmlSettings() => new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        IgnoreComments = true,
        IgnoreWhitespace = true
    };

    private static void ParseLogXmlStream(
        string xmlOutput,
        List<SVNRevisionNode> nodes,
        CancellationToken token)
    {
        using var reader = XmlReader.Create(
            new StringReader(xmlOutput),
            CreateSafeXmlSettings());

        while (reader.Read())
        {
            if (token.IsCancellationRequested)
                break;

            if (reader.NodeType != XmlNodeType.Element || reader.Name != "logentry")
                continue;

            var node = new SVNRevisionNode();

            string revAttr = reader.GetAttribute("revision");
            if (revAttr != null &&
                long.TryParse(
                    revAttr,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long rev))
            {
                node.Revision = rev;
            }

            if (reader.IsEmptyElement)
            {
                nodes.Add(node);
                continue;
            }

            // UWAGA: ReadElementContentAsString() zostawia reader NA NASTĘPNYM
            // węźle. Dlatego po nim robimy continue BEZ reader.Read().
            // Wcześniej Read() przeskakiwał </logentry> i wszystkie wpisy
            // scalały się w jeden node, stąd jedna rewizja na grafie.
            bool hasNode = reader.Read();

            while (hasNode)
            {
                if (token.IsCancellationRequested)
                    break;

                if (reader.NodeType == XmlNodeType.EndElement &&
                    reader.Name == "logentry")
                {
                    break;
                }

                if (reader.NodeType != XmlNodeType.Element)
                {
                    hasNode = reader.Read();
                    continue;
                }

                switch (reader.Name)
                {
                    case "author":
                        node.Author = reader.ReadElementContentAsString();
                        continue;

                    case "date":
                        node.Date = reader.ReadElementContentAsString();
                        continue;

                    case "msg":
                        node.Message = reader.ReadElementContentAsString();
                        continue;

                    case "paths":
                        ParseLogPaths(reader, node, token);
                        break;

                    default:
                        reader.Skip();
                        continue;
                }

                hasNode = reader.Read();
            }

            if (token.IsCancellationRequested)
                break;

            nodes.Add(node);
        }
    }

    private static void ParseLogPaths(
        XmlReader reader,
        SVNRevisionNode node,
        CancellationToken token)
    {
        if (reader.IsEmptyElement)
            return;

        bool hasNode = reader.Read();

        while (hasNode)
        {
            if (token.IsCancellationRequested)
                return;

            if (reader.NodeType == XmlNodeType.EndElement &&
                reader.Name == "paths")
            {
                return;
            }

            if (reader.NodeType != XmlNodeType.Element || reader.Name != "path")
            {
                hasNode = reader.Read();
                continue;
            }

            string action = reader.GetAttribute("action") ?? string.Empty;
            string propMods = reader.GetAttribute("prop-mods") ?? string.Empty;
            string copyPath = reader.GetAttribute("copyfrom-path");
            string copyRevStr = reader.GetAttribute("copyfrom-rev");

            string filePath = reader.ReadElementContentAsString();
            // Reader stoi już na następnym <path> albo </paths>, nie wołamy Read().

            if (string.Equals(propMods, "true", StringComparison.OrdinalIgnoreCase) &&
                IsBranchPath(filePath))
            {
                node.HasMergeInfoChange = true;
            }

            node.ChangedPaths.Add(
                string.IsNullOrEmpty(action)
                    ? filePath
                    : action + " " + filePath);

            if (string.IsNullOrEmpty(node.CopyFromPath) &&
                !string.IsNullOrEmpty(copyPath) &&
                IsBranchOrTagRoot(filePath))
            {
                node.CopyFromPath = copyPath;

                if (long.TryParse(
                        copyRevStr,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long copyRev))
                {
                    node.CopyFromRev = copyRev;
                }
            }

            continue;
        }
    }

    private static bool IsBranchPath(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return false;

        return filePath == "/trunk" ||
               filePath.EndsWith("/trunk", StringComparison.OrdinalIgnoreCase) ||
               IsBranchOrTagRoot(filePath);
    }

    private static bool IsBranchOrTagRoot(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return false;

        // /branches/feature albo /projekt/branches/feature
        var segments = filePath.Trim('/').Split('/');
        if (segments.Length < 2)
            return false;

        string parent = segments[segments.Length - 2];
        return parent == "branches" || parent == "tags";
    }

    public void ForceRefresh()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        _graphLoaded = false;

        if (gameObject.activeInHierarchy)
            _ = LoadGraphAsync(_sessionVersion);
    }

    public void OnItemClicked(SVNGraphItem item, bool multi)
    {
        if (item == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        long revision = item.GetRevision();
        if (revision <= 0)
            return;

        if (multi)
        {
            if (!_selectedRevisions.Remove(revision))
                _selectedRevisions.Add(revision);
        }
        else
        {
            _selectedRevisions.Clear();
            _selectedRevisions.Add(revision);
        }

        SyncVisibleItemState();
    }

    public void SelectRevision(long revision, bool multi = false)
    {
        if (revision <= 0 || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!multi)
            _selectedRevisions.Clear();

        _selectedRevisions.Add(revision);
        SyncVisibleItemState();
    }

    public void ClearSelection()
    {
        _selectedRevisions.Clear();
        SyncVisibleItemState();
    }

    public bool IsRevisionSelected(long revision)
    {
        return _selectedRevisions.Contains(revision);
    }

    public IReadOnlyCollection<long> GetSelectedRevisions()
    {
        var result = new List<long>(_selectedRevisions);
        result.Sort((a, b) => b.CompareTo(a));
        return result;
    }

    public IReadOnlyCollection<SVNGraphItem> GetSelectedItems()
    {
        var result = new List<SVNGraphItem>();

        if (_graphModule == null)
            return result;

        var items = _graphModule.InstantiatedItems;
        if (items == null)
            return result;

        for (int i = 0; i < items.Count; i++)
        {
            var itemGo = items[i];
            if (itemGo == null ||
                !itemGo.TryGetComponent<SVNGraphItem>(out var item) ||
                item == null)
            {
                continue;
            }

            if (_selectedRevisions.Contains(item.GetRevision()))
                result.Add(item);
        }

        return result;
    }

    private bool IsSessionCurrent(int version)
    {
        return !_isDestroyed &&
               !SVNLogBridge.IsShuttingDown &&
               version == _sessionVersion;
    }

    private bool IsSessionActiveOnMainThread(int version)
    {
        return IsSessionCurrent(version) &&
               this != null &&
               gameObject.activeInHierarchy;
    }

    private static string EscapeLogText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
            return text;

        return text
            .Replace("<", "<noparse><</noparse>")
            .Replace(">", "<noparse>></noparse>");
    }

    private static void LogLineSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogLine(message); }
        catch { }
    }

    private static void LogErrorSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogError(message); }
        catch { }
    }

    private static void LogErrorToOutputSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogErrorToOutput(message); }
        catch { }
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown || ex == null)
            return;

        try { SVNLogBridge.LogException(ex); }
        catch { }
    }
}
