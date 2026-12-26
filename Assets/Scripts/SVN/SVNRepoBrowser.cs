using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    public class SVNRepoBrowser : SVNBase, IDisposable
    {
        public static event Action RepoBrowserTabOpened;

        public static void NotifyTabOpened()
        {
            RepoBrowserTabOpened?.Invoke();
        }

        private struct PathEntry
        {
            public string Path;
            public bool IsDirectory;
        }

        private CancellationTokenSource _cts;
        private readonly object _ctsLock = new object();
        private RepoNode _rootNode;
        private SVNProject _pendingProject;
        private int _fetchGeneration;
        private int _disposed;
        private int _ensureLoadingFlag;

        private List<PathEntry> _allPaths;
        private List<RepoNode> _allPathNodes;
        private DateTime _allPathsLoadedAt = DateTime.MinValue;
        private string _allPathsSourceUrl;
        private int _allPathsLoadingFlag;
        private CancellationTokenSource _allPathsCts;
        private readonly object _allPathsCtsLock = new object();

        private const double PathsCacheMinutes = 1.0;
        private const int PathListTimeoutMinutes = 10;

        private int _refreshUiPendingFlag;
        private int _isRenderingFlag;
        private string _lastRenderFingerprint;
        private const int MaxRenderedNodes = 800;

        public SVNRepoBrowser(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (ui.RepoBrowserFilterInput != null)
            {
                ui.RepoBrowserFilterInput.onValueChanged.RemoveAllListeners();
                ui.RepoBrowserFilterInput.onValueChanged.AddListener(OnFilterChanged);
            }

            RepoBrowserTabOpened -= HandleTabOpened;
            RepoBrowserTabOpened += HandleTabOpened;

            manager.OnProjectChanged -= HandleProjectChanged;
            manager.OnProjectChanged += HandleProjectChanged;
        }

        private void HandleTabOpened()
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            if (IsTreeLoaded) return;
            _ = EnsureLoadedAsync();
        }

        private void HandleProjectChanged(SVNProject project)
        {
            if (project == null || Volatile.Read(ref _disposed) == 1) return;

            string newUrl = (project.repoUrl ?? "").TrimEnd('/');
            string currentRoot = (_rootNode?.FullUrl ?? "").TrimEnd('/');
            string currentPaths = (_allPathsSourceUrl ?? "").TrimEnd('/');

            bool rootStale = !string.IsNullOrEmpty(currentRoot) &&
                             !string.Equals(currentRoot, newUrl, StringComparison.OrdinalIgnoreCase);
            bool pathsStale = !string.IsNullOrEmpty(currentPaths) &&
                              !string.Equals(currentPaths, newUrl, StringComparison.OrdinalIgnoreCase);

            if (rootStale || pathsStale)
            {
                _pendingProject = project;
                InvalidatePathCache();
            }
        }

        private void OnFilterChanged(string filter)
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            _lastRenderFingerprint = null;

            if (string.IsNullOrWhiteSpace(filter))
            {
                RefreshUI();
                UpdateStatusLabel(null);
                return;
            }

            RefreshUI();
            _ = EnsurePathsAsync();
        }

        private bool ArePathsFresh =>
            _allPaths != null &&
            (DateTime.UtcNow - _allPathsLoadedAt).TotalMinutes < PathsCacheMinutes &&
            string.Equals(
                (_allPathsSourceUrl ?? "").TrimEnd('/'),
                (svnManager?.RepositoryUrl ?? "").TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);

        public void InvalidatePathCache()
        {
            bool wasLoaded = _rootNode != null;

            _allPaths = null;
            _allPathNodes = null;
            _allPathsLoadedAt = DateTime.MinValue;
            _allPathsSourceUrl = null;
            _lastRenderFingerprint = null;
            _rootNode = null;

            CancelOperations();
            CancelPathsLoad();

            Interlocked.Exchange(ref _ensureLoadingFlag, 0);

            RefreshUI();

            if (wasLoaded && Volatile.Read(ref _disposed) == 0)
            {
                _ = EnsureLoadedAsync();
            }
        }

        private void CancelOperations()
        {
            lock (_ctsLock)
            {
                var oldCts = _cts;
                _cts = null;
                if (oldCts != null)
                {
                    try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                    _ = Task.Delay(1000).ContinueWith(_ => { try { oldCts.Dispose(); } catch { } });
                }
            }
        }

        private void CancelPathsLoad()
        {
            lock (_allPathsCtsLock)
            {
                var oldCts = _allPathsCts;
                _allPathsCts = null;
                if (oldCts != null)
                {
                    try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                    _ = Task.Delay(1000).ContinueWith(_ => { try { oldCts.Dispose(); } catch { } });
                }
            }
        }

        private async Task EnsurePathsAsync()
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            if (ArePathsFresh)
            {
                UpdateStatusLabel(null);
                return;
            }

            if (Interlocked.CompareExchange(ref _allPathsLoadingFlag, 1, 0) == 1)
                return;

            CancellationTokenSource cts = null;
            Stopwatch sw = Stopwatch.StartNew();
            int scannedLines = 0;
            int lastUiUpdateMs = 0;

            try
            {
                string url = ((_pendingProject?.repoUrl ?? svnManager?.RepositoryUrl) ?? "").TrimEnd('/');
                if (string.IsNullOrEmpty(url))
                {
                    SVNLogBridge.LogError("[RepoBrowser] RepositoryUrl is empty — cannot search server.");
                    UpdateStatusLabel("<color=#FF4444>Error: no repository URL set.</color>");
                    return;
                }

                lock (_allPathsCtsLock)
                {
                    var oldCts = _allPathsCts;
                    if (oldCts != null)
                    {
                        try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                        _ = Task.Delay(1000).ContinueWith(_ => { try { oldCts.Dispose(); } catch { } });
                    }
                    cts = new CancellationTokenSource();
                    _allPathsCts = cts;
                }

                cts.CancelAfter(TimeSpan.FromMinutes(PathListTimeoutMinutes));

                SVNLogBridge.LogLine(
                    $"<color=#4FC3F7>[RepoBrowser]</color> SERVER SEARCH: " +
                    $"svn list -R \"{url}\"  (source: {svnManager?.CurrentProject?.projectName ?? "?"})");

                UpdateStatusLabel("<color=#FFCC00>Searching server…</color>");

                var entries = new List<PathEntry>();
                var entriesLock = new object();

                await SvnRunner.RunStreamedAsync(
                    $"list -R \"{EscapeSvnArg(url)}\"",
                    svnManager?.WorkingDir,
                    (line) =>
                    {
                        if (string.IsNullOrWhiteSpace(line)) return;

                        string trimmed = line.TrimEnd('\r');
                        if (string.IsNullOrEmpty(trimmed)) return;

                        bool isDir = trimmed.EndsWith("/", StringComparison.Ordinal);
                        string path = trimmed.TrimEnd('/').Replace('\\', '/').Trim();
                        if (string.IsNullOrEmpty(path)) return;

                        int curCount;
                        lock (entriesLock)
                        {
                            entries.Add(new PathEntry { Path = path, IsDirectory = isDir });
                            curCount = ++scannedLines;
                        }

                        int nowMs = (int)sw.ElapsedMilliseconds;
                        if (nowMs - lastUiUpdateMs >= 250)
                        {
                            lastUiUpdateMs = nowMs;
                            int elapsedSec = nowMs / 1000;
                            UpdateStatusLabel(
                                $"<color=#FFCC00>Scanning server… {curCount}, {elapsedSec}s</color>");
                        }
                    },
                    cts.Token).ConfigureAwait(false);

                sw.Stop();

                if (cts.IsCancellationRequested)
                {
                    SVNLogBridge.LogLine("<color=#FF8800>[RepoBrowser] Path list load cancelled.</color>");
                    UpdateStatusLabel("<color=#FF8800>Search cancelled.</color>");
                    return;
                }

                if (entries.Count == 0)
                {
                    SVNLogBridge.LogError("[RepoBrowser] Path list is empty (server returned no paths).");
                    UpdateStatusLabel("<color=#FF4444>Server returned no paths.</color>");
                    return;
                }

                entries.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));

                _allPaths = entries;
                _allPathNodes = BuildFlatNodesFromPaths(entries, url);
                _allPathsLoadedAt = DateTime.UtcNow;
                _allPathsSourceUrl = url;
                _lastRenderFingerprint = null;

                SVNLogBridge.LogLine(
                    $"<color=green>[RepoBrowser]</color> Loaded {entries.Count} path(s) " +
                    $"from server in {sw.Elapsed.TotalSeconds:F1}s.");

                RefreshUI();
                UpdateStatusLabel(null);
            }
            catch (OperationCanceledException)
            {
                SVNLogBridge.LogLine("<color=#FF8800>[RepoBrowser] Path list load cancelled or timed out.</color>");
                UpdateStatusLabel("<color=#FF8800>Search cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[RepoBrowser] Path list load error: {ex.Message}");
                UpdateStatusLabel($"<color=#FF4444>Search failed: {ex.Message}</color>");
            }
            finally
            {
                Interlocked.Exchange(ref _allPathsLoadingFlag, 0);

                lock (_allPathsCtsLock)
                {
                    if (ReferenceEquals(_allPathsCts, cts))
                        _allPathsCts = null;
                }
                if (cts != null)
                    _ = Task.Delay(1000).ContinueWith(_ => { try { cts.Dispose(); } catch { } });
            }
        }

        private static List<RepoNode> BuildFlatNodesFromPaths(List<PathEntry> entries, string baseUrl)
        {
            var result = new List<RepoNode>(entries.Count);
            var byPath = new Dictionary<string, RepoNode>(entries.Count, StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                string cleanPath = entry.Path.Trim('/');
                if (string.IsNullOrEmpty(cleanPath)) continue;

                string name = GetLastSegment(cleanPath);
                if (string.IsNullOrEmpty(name)) continue;

                int lastSlash = cleanPath.LastIndexOf('/');
                string parentPath = lastSlash >= 0 ? cleanPath.Substring(0, lastSlash) : null;
                byPath.TryGetValue(parentPath ?? "", out RepoNode parentNode);

                var node = new RepoNode
                {
                    Name = name,
                    FullUrl = $"{baseUrl}/{cleanPath}",
                    IsDirectory = entry.IsDirectory,
                    IsLoaded = true,
                    IsExpanded = false,
                    Depth = cleanPath.Count(c => c == '/'),
                    Parent = parentNode,
                    Children = new List<RepoNode>()
                };

                if (parentNode != null)
                    parentNode.Children.Add(node);

                byPath[cleanPath] = node;
                result.Add(node);
            }

            return result;
        }

        private static string EscapeSvnArg(string arg) => SVNShared.EscapeSvnArg(arg);

        private void UpdateStatusLabel(string status)
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            if (svnUI?.RepoBrowserCurrentPathText == null) return;

            string baseUrl = svnManager?.RepositoryUrl ?? "";
            string text = status ?? $"<b>Server:</b> {baseUrl}";

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                if (svnUI?.RepoBrowserCurrentPathText != null)
                    svnUI.RepoBrowserCurrentPathText.text = text;
            });
        }

        public bool IsTreeLoaded => _rootNode != null && _rootNode.IsLoaded;

        public async Task EnsureLoadedAsync()
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            if (IsTreeLoaded) return;

            if (Interlocked.CompareExchange(ref _ensureLoadingFlag, 1, 0) == 1)
                return;

            try
            {
                if (IsTreeLoaded) return;
                await LoadInitialTreeAsync().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _ensureLoadingFlag, 0);
            }
        }

        public async Task LoadInitialTreeAsync()
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            CancelOperations();

            _allPaths = null;
            _allPathNodes = null;
            _allPathsLoadedAt = DateTime.MinValue;
            _allPathsSourceUrl = null;
            _lastRenderFingerprint = null;

            string repoUrl = ((_pendingProject?.repoUrl ?? svnManager?.RepositoryUrl) ?? "").TrimEnd('/');
            _pendingProject = null;

            if (string.IsNullOrEmpty(repoUrl))
            {
                SVNLogBridge.LogError("[RepoBrowser] RepositoryUrl is empty. Cannot load tree.");
                UpdateStatusLabel("<color=#FF4444>Error: no repository URL set.</color>");
                return;
            }

            UpdatePathDisplay(repoUrl);
            SVNLogBridge.LogLine("<color=yellow>[RepoBrowser]</color> Loading server tree...");
            UpdateStatusLabel("<color=#FFCC00>Loading tree…</color>");

            _rootNode = new RepoNode
            {
                Name = "Root",
                FullUrl = repoUrl,
                IsDirectory = true,
                IsLoaded = false,
                IsExpanded = true,          // root zawsze rozwinięty
                Depth = -1,
                Children = new List<RepoNode>()
            };

            await FetchChildrenAsync(_rootNode).ConfigureAwait(false);

            if (Volatile.Read(ref _disposed) == 1) return;

            // Po załadowaniu dzieci root musi być widoczny
            _rootNode.IsLoaded = true;
            _rootNode.IsExpanded = true;

            RefreshUI();
            UpdateStatusLabel(null);

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                string activeFilter = svnUI?.RepoBrowserFilterInput?.text;
                if (!string.IsNullOrWhiteSpace(activeFilter))
                    _ = EnsurePathsAsync();
            });
        }

        private async Task FetchChildrenAsync(RepoNode parentNode)
        {
            if (parentNode == null || Volatile.Read(ref _disposed) == 1) return;

            if (Interlocked.CompareExchange(ref parentNode._isLoadingFlag, 1, 0) != 0)
                return;

            if (parentNode.Children == null)
                parentNode.Children = new List<RepoNode>();

            int generation = Interlocked.Increment(ref _fetchGeneration);

            CancellationTokenSource cts;
            lock (_ctsLock)
            {
                var oldCts = _cts;
                if (oldCts != null)
                {
                    try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                    _ = Task.Delay(1000).ContinueWith(_ => { try { oldCts.Dispose(); } catch { } });
                }
                cts = new CancellationTokenSource();
                _cts = cts;
            }

            try
            {
                string output = await SvnRunner.RunAsync(
                    $"list --xml \"{EscapeSvnArg(parentNode.FullUrl)}\"",
                    svnManager?.WorkingDir,
                    token: cts.Token).ConfigureAwait(false);

                if (generation != Volatile.Read(ref _fetchGeneration))
                    return;

                var newChildren = new List<RepoNode>();

                if (!string.IsNullOrWhiteSpace(output))
                {
                    int xmlStartIndex = output.IndexOf("<?xml", StringComparison.OrdinalIgnoreCase);
                    if (xmlStartIndex < 0)
                        xmlStartIndex = output.IndexOf("<lists", StringComparison.OrdinalIgnoreCase);
                    if (xmlStartIndex < 0)
                        xmlStartIndex = output.IndexOf("<list", StringComparison.OrdinalIgnoreCase);
                    if (xmlStartIndex > 0)
                        output = output.Substring(xmlStartIndex);

                    XDocument doc;
                    try { doc = XDocument.Parse(output); }
                    catch (Exception parseEx)
                    {
                        SVNLogBridge.LogError($"[RepoBrowser] XML parse error: {parseEx.Message}");
                        UpdateStatusLabel("<color=#FF4444>XML parse error.</color>");
                        return;
                    }

                    foreach (var entry in doc.Descendants().Where(e => e.Name.LocalName == "entry"))
                    {
                        string kind = (string)entry.Attribute("kind");
                        var nameElement = entry.Elements().FirstOrDefault(e => e.Name.LocalName == "name");
                        string path = nameElement?.Value;
                        if (string.IsNullOrEmpty(path)) continue;

                        bool isDir = kind == "dir";
                        string cleanName = path.Trim('/');
                        if (string.IsNullOrEmpty(cleanName) || cleanName == "." || cleanName == "..") continue;

                        var commitElement = entry.Elements().FirstOrDefault(e => e.Name.LocalName == "commit");
                        string rev = commitElement?.Attribute("revision")?.Value ?? "";
                        string author = commitElement?.Elements()
                            .FirstOrDefault(e => e.Name.LocalName == "author")?.Value ?? "";

                        newChildren.Add(new RepoNode
                        {
                            Name = cleanName,
                            FullUrl = $"{parentNode.FullUrl.TrimEnd('/')}/{cleanName}",
                            IsDirectory = isDir,
                            Depth = parentNode.Depth + 1,
                            IsLoaded = false,
                            IsExpanded = false,
                            Parent = parentNode,
                            LastChangedRev = rev,
                            LastChangedAuthor = author,
                            Children = new List<RepoNode>()
                        });
                    }

                    newChildren = newChildren
                        .OrderByDescending(n => n.IsDirectory)
                        .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                parentNode.Children = newChildren;
                parentNode.IsLoaded = true;

                SVNLogBridge.LogLine(
                    $"<color=#4FC3F7>[RepoBrowser]</color> Loaded {newChildren.Count} item(s) for '{parentNode.Name}'.");

                _lastRenderFingerprint = null;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[RepoBrowser] Fetch error: {ex.Message}");
                UpdateStatusLabel("<color=#FF4444>Failed to load folder from server.</color>");
            }
            finally
            {
                Interlocked.Exchange(ref parentNode._isLoadingFlag, 0);

                lock (_ctsLock)
                {
                    if (ReferenceEquals(_cts, cts))
                        _cts = null;
                }
                _ = Task.Delay(1000).ContinueWith(_ => { try { cts.Dispose(); } catch { } });
            }
        }

        private void RefreshUIImpl()
        {
            if (svnUI?.RepoBrowserContentRoot == null) return;
            if (svnUI?.RepoBrowserItemPrefab == null)
            {
                SVNLogBridge.LogError("[RepoBrowser] RepoBrowserItemPrefab is null!");
                return;
            }

            string filter = svnUI.RepoBrowserFilterInput != null
                ? svnUI.RepoBrowserFilterInput.text
                : "";

            bool isFiltering = !string.IsNullOrWhiteSpace(filter);

            List<RepoNode> nodesToDisplay;

            if (isFiltering)
            {
                nodesToDisplay = BuildFilteredNodes(filter.Trim());

                SVNLogBridge.LogLine(
                    $"<color=#4FC3F7>[RepoBrowser]</color> Filter '{filter}' → " +
                    $"{nodesToDisplay.Count} match(es) of {(_allPaths?.Count ?? 0)}");

                if (nodesToDisplay.Count == 0)
                {
                    if (_allPaths == null)
                        UpdateStatusLabel("<color=#FFCC00>Searching server…</color>");
                    else
                        UpdateStatusLabel(
                            $"<color=#FF8800>No match for '{filter}' ({_allPaths.Count} paths).</color>");
                }
                else
                {
                    UpdateStatusLabel(
                        $"<color=#66FF66>{nodesToDisplay.Count} match(es) of {_allPaths.Count}</color>");
                }
            }
            else
            {
                if (_rootNode == null)
                {
                    ClearRoot();
                    _lastRenderFingerprint = null;
                    UpdateStatusLabel("<color=#FFCC00>Tree not loaded.</color>");
                    return;
                }

                nodesToDisplay = new List<RepoNode>();
                GetVisibleNodesNormal(_rootNode, nodesToDisplay);

                // Debug – pokaż ile węzłów mamy
                SVNLogBridge.LogLine(
                    $"<color=#4FC3F7>[RepoBrowser]</color> Visible nodes: {nodesToDisplay.Count} " +
                    $"(root loaded={_rootNode.IsLoaded}, children={_rootNode.Children?.Count ?? 0})");
            }

            string fingerprint = BuildFingerprint(nodesToDisplay, isFiltering, filter);
            if (fingerprint == _lastRenderFingerprint &&
                svnUI.RepoBrowserContentRoot.childCount > 0)
                return;

            _lastRenderFingerprint = fingerprint;

            bool capped = false;
            if (nodesToDisplay.Count > MaxRenderedNodes)
            {
                nodesToDisplay = nodesToDisplay.GetRange(0, MaxRenderedNodes);
                capped = true;
            }

            RenderNodeList(nodesToDisplay, isFiltering);

            if (capped)
            {
                UpdateStatusLabel(
                    $"<color=#FF8800>Showing first {MaxRenderedNodes} items — refine the filter.</color>");
            }
        }

        private void GetVisibleNodesNormal(RepoNode node, List<RepoNode> result)
        {
            if (node == null) return;
            if (result.Count >= MaxRenderedNodes * 2) return;

            // Root (Depth == -1) NIE dodajemy – tylko jego dzieci
            if (node.Depth >= 0)
                result.Add(node);

            if (node.IsDirectory && node.IsExpanded && node.IsLoaded && node.Children != null)
            {
                foreach (var child in node.Children)
                {
                    GetVisibleNodesNormal(child, result);
                    if (result.Count >= MaxRenderedNodes * 2) return;
                }
            }
        }

        private void RenderNodeList(List<RepoNode> nodesToDisplay, bool isFiltering)
        {
            var contentRoot = svnUI.RepoBrowserContentRoot;
            if (contentRoot == null) return;

            var layoutGroup = contentRoot.GetComponent<VerticalLayoutGroup>();
            var sizeFitter = contentRoot.GetComponent<ContentSizeFitter>();

            bool layoutWasEnabled = layoutGroup != null && layoutGroup.enabled;
            bool fitterWasEnabled = sizeFitter != null && sizeFitter.enabled;

            if (layoutGroup != null) layoutGroup.enabled = false;
            if (sizeFitter != null) sizeFitter.enabled = false;

            try
            {
                ClearRoot();

                if (nodesToDisplay != null && nodesToDisplay.Count > 0)
                {
                    foreach (var node in nodesToDisplay)
                    {
                        var obj = UnityEngine.Object.Instantiate(
                            svnUI.RepoBrowserItemPrefab, contentRoot);

                        var ui = obj.GetComponent<RepoBrowserItemUI>();
                        if (ui != null)
                        {
                            // Przekazujemy isFiltering – fold button będzie ukryty przy filtrze
                            ui.Initialize(node, this, isFiltering);

                            if (node.IsDirectory && !isFiltering)
                            {
                                ui.UpdateArrowVisual(node.IsExpanded);
                            }

                            node.UiInstance = ui;
                        }
                    }
                }
                else
                {
                    SVNLogBridge.LogLine("<color=#FF8800>[RepoBrowser]</color> No nodes to render.");
                }

                if (layoutGroup != null && layoutWasEnabled) layoutGroup.enabled = true;
                if (sizeFitter != null && fitterWasEnabled) sizeFitter.enabled = true;

                foreach (Transform child in contentRoot)
                {
                    var tmps = child.GetComponentsInChildren<TMPro.TMP_Text>(true);
                    foreach (var tmp in tmps)
                    {
                        if (tmp != null)
                            tmp.ForceMeshUpdate(true, true);
                    }
                }

                Canvas.ForceUpdateCanvases();

                if (contentRoot is RectTransform rect)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(rect);

                    var scrollRect = rect.GetComponentInParent<ScrollRect>();
                    if (scrollRect != null)
                        scrollRect.verticalNormalizedPosition = 1f;
                }
            }
            catch (Exception ex)
            {
                if (layoutGroup != null && layoutWasEnabled) layoutGroup.enabled = true;
                if (sizeFitter != null && fitterWasEnabled) sizeFitter.enabled = true;
                SVNLogBridge.LogError($"[RepoBrowser] RenderNodeList error: {ex.Message}");
                throw;
            }
        }

        public async void ToggleNode(RepoNode node)
        {
            try
            {
                await ToggleNodeAsync(node);
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[RepoBrowser] Toggle error: {ex.Message}");
            }
        }

        private async Task ToggleNodeAsync(RepoNode node)
        {
            if (node == null || !node.IsDirectory) return;
            if (node.IsLoading) return;

            if (node.IsExpanded)
            {
                node.IsExpanded = false;
                _lastRenderFingerprint = null;
                RefreshUI();
                return;
            }

            if (!node.IsLoaded)
            {
                await FetchChildrenAsync(node).ConfigureAwait(false);
                if (!node.IsLoaded) return;
            }

            node.IsExpanded = true;
            _lastRenderFingerprint = null;
            RefreshUI();
        }

        public void RefreshUI()
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            if (Interlocked.CompareExchange(ref _refreshUiPendingFlag, 1, 0) == 1)
                return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                Interlocked.Exchange(ref _refreshUiPendingFlag, 0);
                if (Volatile.Read(ref _disposed) == 1) return;
                RefreshUICore();
            });
        }

        private void RefreshUICore()
        {
            if (Interlocked.CompareExchange(ref _isRenderingFlag, 1, 0) == 1) return;
            try
            {
                RefreshUIImpl();
            }
            finally
            {
                Interlocked.Exchange(ref _isRenderingFlag, 0);
            }
        }

        private static string BuildFingerprint(List<RepoNode> nodes, bool isFiltering, string filter)
        {
            var sb = new StringBuilder(64 + (nodes?.Count ?? 0) * 24);
            sb.Append(isFiltering ? $"F|{filter}|" : "T|");
            if (nodes == null || nodes.Count == 0) return sb.ToString();

            sb.Append(nodes.Count).Append('|');
            foreach (var n in nodes)
            {
                sb.Append(n.FullUrl ?? "").Append('|');
                sb.Append(n.IsDirectory ? 'D' : 'F').Append('|');
                sb.Append(n.IsExpanded ? '1' : '0').Append('|');
                sb.Append(n.LastChangedRev ?? "").Append('|');
            }
            return sb.ToString();
        }

        private List<RepoNode> BuildFilteredNodes(string filter)
        {
            if (_allPathNodes == null || _allPathNodes.Count == 0)
                return new List<RepoNode>();

            var result = new List<RepoNode>(Math.Min(_allPathNodes.Count, MaxRenderedNodes));

            foreach (var node in _allPathNodes)
            {
                if (result.Count >= MaxRenderedNodes) break;
                if (node.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                result.Add(node);
            }

            return result;
        }

        private static string GetLastSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            int idx = path.LastIndexOf('/');
            return idx < 0 ? path : path.Substring(idx + 1);
        }

        private void BindExpandButtonIfPresent(RepoBrowserItemUI ui, RepoNode node)
        {
            if (ui == null || node == null) return;

            var type = ui.GetType();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            string[] candidateNames = { "expandButton", "ExpandButton", "arrowButton", "ArrowButton", "toggleButton", "ToggleButton" };
            foreach (var name in candidateNames)
            {
                var field = type.GetField(name, flags);
                if (field?.GetValue(ui) is Button fieldBtn)
                {
                    fieldBtn.interactable = true;
                    fieldBtn.onClick.RemoveAllListeners();
                    fieldBtn.onClick.AddListener(() => ToggleNode(node));
                    return;
                }

                var prop = type.GetProperty(name, flags);
                if (prop?.GetValue(ui) is Button propBtn)
                {
                    propBtn.interactable = true;
                    propBtn.onClick.RemoveAllListeners();
                    propBtn.onClick.AddListener(() => ToggleNode(node));
                    return;
                }
            }
        }

        private void ClearRoot()
        {
            if (svnUI?.RepoBrowserContentRoot == null) return;

            var toDestroy = new List<GameObject>(svnUI.RepoBrowserContentRoot.childCount);
            foreach (Transform child in svnUI.RepoBrowserContentRoot)
                toDestroy.Add(child.gameObject);

            foreach (var go in toDestroy)
            {
                go.SetActive(false);
                go.transform.SetParent(null, false);
                UnityEngine.Object.Destroy(go);
            }
        }

        public void CollapseAllToRoot()
        {
            if (_rootNode == null || !_rootNode.IsLoaded) return;

            if (_rootNode.Children != null)
            {
                foreach (var child in _rootNode.Children)
                    child.IsExpanded = false;
            }

            _lastRenderFingerprint = null;
            RefreshUI();
            SVNLogBridge.LogLine("<color=yellow>[RepoBrowser]</color> Tree collapsed to root.");
        }

        private void UpdatePathDisplay(string path)
        {
            if (Volatile.Read(ref _disposed) == 1) return;
            if (svnUI?.RepoBrowserCurrentPathText == null) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (Volatile.Read(ref _disposed) == 1) return;
                if (svnUI?.RepoBrowserCurrentPathText != null)
                    svnUI.RepoBrowserCurrentPathText.text = $"<b>Server:</b> {path}";
            });
        }

        public void GoUp()
        {
            if (_rootNode == null) return;

            if (!string.IsNullOrEmpty(svnUI?.RepoBrowserFilterInput?.text))
            {
                SVNLogBridge.LogLine("<color=#8B0000>[RepoBrowser]</color> Clear filter first.");
                return;
            }

            RepoNode deepestExpanded = null;
            FindDeepestVisibleExpanded(_rootNode, ref deepestExpanded);

            if (deepestExpanded != null)
            {
                deepestExpanded.IsExpanded = false;
                _lastRenderFingerprint = null;
                RefreshUI();
            }
            else
            {
                SVNLogBridge.LogLine("<color=#8B0000>[RepoBrowser]</color> Already at the root.");
            }
        }

        private static void FindDeepestVisibleExpanded(RepoNode node, ref RepoNode result)
        {
            if (node == null) return;

            bool isExpandableCandidate =
                node.Depth >= 0 &&
                node.IsDirectory &&
                node.IsExpanded &&
                node.IsLoaded &&
                node.Children != null &&
                node.Children.Count > 0;

            if (isExpandableCandidate)
                result = node;

            if (node.IsExpanded && node.IsLoaded && node.Children != null)
            {
                foreach (var child in node.Children)
                    FindDeepestVisibleExpanded(child, ref result);
            }
        }

        public void CheckoutFolder(RepoNode node)
        {
            if (node == null || !node.IsDirectory) return;

            if (svnUI.CheckoutRepoUrlInput != null)
                svnUI.CheckoutRepoUrlInput.text = node.FullUrl;

            if (svnUI.CheckoutDestFolderInput != null && !string.IsNullOrEmpty(svnManager?.WorkingDir))
                svnUI.CheckoutDestFolderInput.text = svnManager.WorkingDir;

            if (svnUI.CheckoutPrivateKeyInput != null)
                svnUI.CheckoutPrivateKeyInput.text = svnManager.CurrentKey;

            svnManager.PanelHandler?.Button_OpenCheckout();
            SVNLogBridge.LogLine($"<color=yellow>[RepoBrowser]</color> Ready to checkout: {node.FullUrl}");
        }

        public void CopyRelativePath(RepoNode node)
        {
            if (node == null) return;

            string baseUrl = (svnManager?.RepositoryUrl ?? "").TrimEnd('/');
            string fullPath = (node.FullUrl ?? "").TrimEnd('/');

            if (!string.IsNullOrEmpty(baseUrl) &&
                fullPath.StartsWith(baseUrl, StringComparison.OrdinalIgnoreCase))
            {
                string relativePath = fullPath.Substring(baseUrl.Length).TrimStart('/');
                GUIUtility.systemCopyBuffer = relativePath;
                SVNLogBridge.LogLine($"<color=yellow>[RepoBrowser]</color> Copied relative path: {relativePath}");
            }
            else
            {
                GUIUtility.systemCopyBuffer = fullPath;
                SVNLogBridge.LogLine($"<color=yellow>[RepoBrowser]</color> Copied path: {fullPath}");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            RepoBrowserTabOpened -= HandleTabOpened;

            if (svnManager != null)
                svnManager.OnProjectChanged -= HandleProjectChanged;

            if (svnUI?.RepoBrowserFilterInput != null)
                svnUI.RepoBrowserFilterInput.onValueChanged.RemoveListener(OnFilterChanged);

            CancelOperations();
            CancelPathsLoad();
        }
    }
}
