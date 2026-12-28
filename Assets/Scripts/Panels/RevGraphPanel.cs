using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using SVN.Core;
using TMPro;
using UnityEngine;

public class RevGraphPanel : MonoBehaviour
{
    [SerializeField] private TMP_InputField branchFilterInput;

    [SerializeField, Tooltip("Max revisions fetched for the graph (0 = unlimited, not recommended for huge repos).")]
    private int maxRevisions = 2000;

    private SVNUI _svnUI;
    private SVNManager _svnManager;
    private SVNRevGraph _graphModule;

    private Coroutine _debounceCoroutine;
    private Coroutine _populateFilesCoroutine;
    private CancellationTokenSource _loadCts;

    private bool _graphLoaded;
    private bool _isDestroyed;
    private bool _filterListenerAttached;
    private int _sessionVersion;

    private string _lastWorkingDir;
    private string _cachedXmlOutput;

    private readonly HashSet<SVNGraphItem> _selectedItems = new();

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        AttachFilterListener();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        int version = Interlocked.Increment(ref _sessionVersion);

        if (SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        AttachFilterListener();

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
                    while (_svnManager != null && _svnManager.IsProcessing && IsSessionActive(version))
                    {
                        await Task.Yield();
                    }
                }

                if (!IsSessionActive(version))
                    return;

                if (!CanLoadGraph())
                {
                    LogLineSafe($"<color={SVNColors.Warning}>Please select a project first.</color>");
                    return;
                }
            }

            if (HasWorkingDirChanged())
            {
                _graphLoaded = false;
                _lastWorkingDir = _svnManager.WorkingDir;
            }

            if (!_graphLoaded)
            {
                LogLineSafe($"<color={SVNColors.Warning}>[Graph]</color> Loading revision structure...");
                await LoadGraphAsync(version);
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
        Interlocked.Increment(ref _sessionVersion);
        StopPanelCoroutines();
        CancelLoading();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        StopPanelCoroutines();
        CancelLoading();
        DetachFilterListener();

        _selectedItems.Clear();
        _cachedXmlOutput = null;
        _svnUI = null;
        _svnManager = null;
        _graphModule = null;
    }

    private void EnsureBound()
    {
        var manager = SVNManager.Instance;
        if (_svnManager != manager)
        {
            _svnManager = manager;
            _graphModule = null;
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

    private void StopPanelCoroutines()
    {
        if (_debounceCoroutine != null)
        {
            try { StopCoroutine(_debounceCoroutine); }
            catch { }
            _debounceCoroutine = null;
        }

        if (_populateFilesCoroutine != null)
        {
            try { StopCoroutine(_populateFilesCoroutine); }
            catch { }
            _populateFilesCoroutine = null;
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

        _debounceCoroutine = StartCoroutine(ApplyFilterAfterDelay(filterText ?? string.Empty));
    }

    private IEnumerator ApplyFilterAfterDelay(string filterText)
    {
        yield return new WaitForSeconds(0.3f);
        _debounceCoroutine = null;

        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !isActiveAndEnabled)
            yield break;

        ApplyFilter(filterText);
    }

    private void ApplyFilter(string filterText)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        if (_graphModule == null)
            return;

        var items = _graphModule.InstantiatedItems;
        if (items == null || items.Count == 0)
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Graph Filter]</color> Graph is not yet loaded.");
            return;
        }

        string safeFilter = filterText ?? string.Empty;
        string filterTrimmed = safeFilter.Trim();
        bool hasFilter = !string.IsNullOrEmpty(filterTrimmed);
        int matchedCount = 0;

        foreach (GameObject itemGo in items)
        {
            if (itemGo == null || !itemGo.TryGetComponent<SVNGraphItem>(out var item))
                continue;

            bool matches = !hasFilter || MatchesFilter(item, filterTrimmed);
            if (itemGo.activeSelf != matches)
                itemGo.SetActive(matches);

            if (matches)
            {
                matchedCount++;
                item.ApplyHighlight(hasFilter ? safeFilter : null);
            }
        }

        LogLineSafe($"<color={SVNColors.Warning}>[Graph Filter]</color> Found {matchedCount} matching \"{safeFilter}\".");
    }

    private static bool MatchesFilter(SVNGraphItem item, string filter)
    {
        if (item == null)
            return false;

        if ((item.GetBranchName() ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if ((item.GetMessage() ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if ((item.GetAuthor() ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if (item.GetRevision().ToString().Contains(filter))
            return true;

        var paths = item.GetChangedPaths();
        if (paths == null)
            return false;

        foreach (string fullPath in paths)
        {
            if (string.IsNullOrEmpty(fullPath))
                continue;

            string filePath = fullPath.Length > 2 ? fullPath.Substring(2).Trim() : fullPath;
            if (filePath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            string fileName = Path.GetFileName(filePath);
            if (!string.IsNullOrEmpty(fileName) && fileName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        return false;
    }

    public Task LoadGraphAsync() => LoadGraphAsync(_sessionVersion);

    private async Task LoadGraphAsync(int expectedVersion)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (_populateFilesCoroutine != null)
        {
            try { StopCoroutine(_populateFilesCoroutine); }
            catch { }
            _populateFilesCoroutine = null;
        }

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
                _graphLoaded = false;
                return;
            }

            List<SVNRevisionNode> nodes = await FetchLogStructureAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested || !IsSessionActive(expectedVersion))
            {
                _graphLoaded = false;
                return;
            }

            if (_graphModule == null)
            {
                LogErrorSafe("Module SVNRevGraph not found in SVNManager!");
                _graphLoaded = false;
                return;
            }

            GraphData graphData = await Task.Run(() => SVNGraphRenderer.AnalyzeBranches(nodes), token).ConfigureAwait(false);
            if (token.IsCancellationRequested || !IsSessionActive(expectedVersion))
            {
                _graphLoaded = false;
                return;
            }

            if (graphData == null)
            {
                LogErrorToOutputSafe("[SVN] Failed to analyze branches.");
                _graphLoaded = false;
                return;
            }

            string xmlSnapshot = _cachedXmlOutput;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                try
                {
                    if (!IsSessionActive(expectedVersion) || token.IsCancellationRequested)
                    {
                        tcs.SetResult(false);
                        return;
                    }

                    _selectedItems.Clear();
                    _graphModule.RenderGraphWithData(graphData, nodes);
                    LogLineSafe($"<color={SVNColors.StatusAdded}>Graph structure loaded successfully.</color>");

                    if (branchFilterInput != null && !string.IsNullOrEmpty(branchFilterInput.text))
                        ApplyFilter(branchFilterInput.text);

                    if (!string.IsNullOrEmpty(xmlSnapshot) && gameObject.activeInHierarchy)
                        _populateFilesCoroutine = StartCoroutine(PopulateFilesInBackgroundRoutine(xmlSnapshot, token, expectedVersion));

                    tcs.SetResult(true);
                }
                catch (Exception ex)
                {
                    LogErrorSafe($"[SVN Graph Render Error] {ex.Message}");
                    tcs.SetResult(false);
                }
            });

            bool rendered = await tcs.Task.ConfigureAwait(false);
            _graphLoaded = rendered;
        }
        catch (OperationCanceledException)
        {
            _graphLoaded = false;
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                LogLineSafe($"<color={SVNColors.Warning}>[Graph] Loading cancelled.</color>");
        }
        catch (Exception ex)
        {
            _graphLoaded = false;
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                LogErrorSafe($"[SVN Graph Error] {ex.Message}");
        }
    }

    public async void Button_RefreshGraph()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        LogLineSafe($"<color={SVNColors.Warning}>[Graph]</color> Refreshing graph...");
        await LoadGraphAsync(_sessionVersion);
    }

    public void Button_CollapseAll() => _graphModule?.CollapseAll();
    public void Button_ExpandAll() => _graphModule?.ExpandAll();
    public void Button_ExportHistoryToTxt() => _graphModule?.ExportHistoryToTxt();

    private bool CanLoadGraph()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return false;

        EnsureBound();
        return _svnManager != null && !string.IsNullOrEmpty(_svnManager.WorkingDir);
    }

    private bool HasWorkingDirChanged()
        => _svnManager != null && !string.Equals(_svnManager.WorkingDir, _lastWorkingDir, StringComparison.Ordinal);

    private void CancelLoading()
    {
        CancellationTokenSource cts = _loadCts;
        _loadCts = null;
        if (cts == null)
            return;

        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch { }

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1000).ConfigureAwait(false); }
            catch { }
            finally
            {
                try { cts.Dispose(); }
                catch { }
            }
        });
    }

    private async Task<List<SVNRevisionNode>> FetchLogStructureAsync(CancellationToken token = default)
    {
        EnsureBound();
        if (_svnManager == null || string.IsNullOrEmpty(_svnManager.WorkingDir))
            return new List<SVNRevisionNode>();

        string limitArg = maxRevisions > 0 ? $" -l {maxRevisions}" : string.Empty;
        string xmlOutput = await SvnRunner.RunAsync(
                $"log --xml --verbose -r HEAD:1{limitArg} ^/",
                _svnManager.WorkingDir, token: token)
            .ConfigureAwait(false);

        if (string.IsNullOrEmpty(xmlOutput))
            return new List<SVNRevisionNode>();

        _cachedXmlOutput = xmlOutput;

        try
        {
            var nodes = await Task.Run(() =>
            {
                var parsed = new List<SVNRevisionNode>();
                ParseLogXmlStream(xmlOutput, parsed, token, fastMode: true);
                parsed.Sort((a, b) => a.Revision.CompareTo(b.Revision));
                return parsed;
            }, token).ConfigureAwait(false);

            LogLineSafe($"<color={SVNColors.Warning}>[Graph]</color> Parsed {nodes.Count} revisions.");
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

    private static XmlReaderSettings CreateSafeXmlSettings() => new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Prohibit,
        IgnoreComments = true,
        IgnoreWhitespace = true
    };

    private static void ParseLogXmlStream(string xmlOutput, List<SVNRevisionNode> nodes, CancellationToken token, bool fastMode = false)
    {
        using var reader = XmlReader.Create(new StringReader(xmlOutput), CreateSafeXmlSettings());
        while (reader.Read())
        {
            if (token.IsCancellationRequested)
                break;

            if (reader.NodeType != XmlNodeType.Element || reader.Name != "logentry")
                continue;

            var node = new SVNRevisionNode();
            string revAttr = reader.GetAttribute("revision");
            if (revAttr != null && long.TryParse(revAttr, out long rev))
                node.Revision = rev;

            bool foundBranchIndicator = false;

            // UWAGA: ReadElementContentAsString() zostawia reader NA NASTĘPNYM
            // węźle. Dlatego po nim robimy continue BEZ reader.Read().
            // Wcześniej Read() przeskakiwał </logentry> i wszystkie wpisy
            // scalały się w jeden node, stąd jedna rewizja na grafie.
            bool hasNode = reader.Read();
            while (hasNode)
            {
                if (token.IsCancellationRequested)
                    break;

                if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "logentry")
                    break;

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
                        ParseLogPaths(reader, node, token, fastMode, ref foundBranchIndicator);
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

    private static void ParseLogPaths(XmlReader reader, SVNRevisionNode node, CancellationToken token, bool fastMode, ref bool foundBranchIndicator)
    {
        bool hasNode = reader.Read();
        while (hasNode)
        {
            if (token.IsCancellationRequested)
                return;

            if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "paths")
                return;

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

            if (propMods == "true" && IsBranchPath(filePath))
                node.HasMergeInfoChange = true;

            if (action == "A" || action == "R")
            {
                node.ChangedPaths.Add($"{action} {filePath}");

                if (!string.IsNullOrEmpty(copyPath) && IsBranchOrTagRoot(filePath))
                {
                    node.CopyFromPath = copyPath;
                    if (long.TryParse(copyRevStr, out long copyRev))
                        node.CopyFromRev = copyRev;
                }
            }
            else if (!fastMode || !foundBranchIndicator)
            {
                node.ChangedPaths.Add($"{action} {filePath}");
                foundBranchIndicator = true;
            }

            continue;
        }
    }

    private static Dictionary<long, List<string>> ParseFilesXml(string xmlSnapshot, CancellationToken token)
    {
        var filesDict = new Dictionary<long, List<string>>();

        using var reader = XmlReader.Create(new StringReader(xmlSnapshot), CreateSafeXmlSettings());
        while (reader.Read())
        {
            if (token.IsCancellationRequested)
                break;

            if (reader.NodeType != XmlNodeType.Element || reader.Name != "logentry")
                continue;

            long currentRev = -1;
            string revAttr = reader.GetAttribute("revision");
            if (revAttr != null && long.TryParse(revAttr, out long rev))
                currentRev = rev;

            bool hasNode = reader.Read();
            while (hasNode)
            {
                if (token.IsCancellationRequested)
                    break;

                if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "logentry")
                    break;

                if (reader.NodeType == XmlNodeType.Element && reader.Name == "path")
                {
                    string action = reader.GetAttribute("action") ?? string.Empty;
                    string filePath = reader.ReadElementContentAsString();
                    // Reader stoi na następnym węźle, continue bez Read().

                    if (!filesDict.TryGetValue(currentRev, out var list))
                    {
                        list = new List<string>();
                        filesDict[currentRev] = list;
                    }

                    list.Add($"{action} {filePath}");
                    continue;
                }

                hasNode = reader.Read();
            }
        }

        return filesDict;
    }

    private IEnumerator PopulateFilesInBackgroundRoutine(string xmlSnapshot, CancellationToken token, int expectedVersion)
    {
        LogLineSafe($"<color={SVNColors.Warning}>[Graph] Fetching file details in background...</color>");

        Task<Dictionary<long, List<string>>> parseTask =
            Task.Run(() => ParseFilesXml(xmlSnapshot, token), token);

        while (!parseTask.IsCompleted)
            yield return null;

        if (parseTask.IsFaulted)
        {
            LogErrorToOutputSafe($"[Graph] Background file parse failed: {parseTask.Exception?.GetBaseException()?.Message}");
            _populateFilesCoroutine = null;
            yield break;
        }

        if (token.IsCancellationRequested || !IsSessionActive(expectedVersion))
        {
            _populateFilesCoroutine = null;
            yield break;
        }

        Dictionary<long, List<string>> filesDict = parseTask.Result;

        var items = _graphModule?.InstantiatedItems;
        if (items == null)
        {
            _populateFilesCoroutine = null;
            yield break;
        }

        int processed = 0;

        foreach (GameObject itemGo in items)
        {
            if (token.IsCancellationRequested || !IsSessionActive(expectedVersion))
            {
                _populateFilesCoroutine = null;
                yield break;
            }

            if (itemGo == null || !itemGo.TryGetComponent<SVNGraphItem>(out var item))
                continue;

            long rev = item.GetRevision();
            if (filesDict.TryGetValue(rev, out var paths))
                item.SetChangedPaths(paths);

            processed++;
            if (processed % 100 == 0)
                yield return null;
        }

        if (string.Equals(_cachedXmlOutput, xmlSnapshot, StringComparison.Ordinal))
            _cachedXmlOutput = null;

        _populateFilesCoroutine = null;
        LogLineSafe($"<color={SVNColors.StatusAdded}>[Graph] All file details loaded.</color>");
    }

    private static bool IsBranchPath(string filePath)
    {
        return filePath == "/trunk" ||
               filePath.EndsWith("/trunk", StringComparison.OrdinalIgnoreCase) ||
               IsBranchOrTagRoot(filePath);
    }

    private static bool IsBranchOrTagRoot(string filePath)
    {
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

        if (!multi)
        {
            foreach (SVNGraphItem s in _selectedItems)
            {
                if (s != null)
                    s.SetSelected(false);
            }
            _selectedItems.Clear();
        }

        if (_selectedItems.Contains(item))
        {
            item.SetSelected(false);
            _selectedItems.Remove(item);
        }
        else
        {
            item.SetSelected(true);
            _selectedItems.Add(item);
        }
    }

    public IReadOnlyCollection<SVNGraphItem> GetSelectedItems()
    {
        _selectedItems.RemoveWhere(x => x == null);
        return _selectedItems;
    }

    private bool IsSessionActive(int version)
    {
        return !_isDestroyed &&
               !SVNLogBridge.IsShuttingDown &&
               this != null &&
               gameObject.activeInHierarchy &&
               version == _sessionVersion;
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