using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace SVN.Core
{
    public class SVNRevGraph : SVNBase
    {
        private static readonly Regex RevertRegex = new Regex(
            @"(?:revert(?:ing|ed)?|undo)(?:\s+of)?\s+(?:revision\s+)?r?(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex CherryPickRegex = new Regex(
            @"cherry[-\s]?pick(?:ed|ing)?(?:\s+from)?\s+(?:revision\s+)?r?(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex TagRegex = new Regex(
            @"(?:tag|release|version)\s*:?\s*([v\d][\w\.\-]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex HexColorRegex = new Regex(
            "^#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?$",
            RegexOptions.Compiled);

        private SVNVirtualList _virtualList;

        private List<SVNRevisionNode> _sortedNodes = new List<SVNRevisionNode>();
        private GraphData _graphData;
        private List<RenderItemData> _renderData = new List<RenderItemData>();

        private readonly Dictionary<long, int> _indexByRevision =
            new Dictionary<long, int>();
        private readonly Dictionary<long, SVNRevisionNode> _nodeByRevision =
            new Dictionary<long, SVNRevisionNode>();

        private int _renderDataVersion;
        private readonly StringBuilder _sb = new StringBuilder(512);

        private struct CommitAnalysis
        {
            public bool IsRevert;
            public string RevertedRevision;
            public bool IsCherryPick;
            public string CherryPickRevision;
            public bool HasPropsChange;
            public string PropsType;
            public bool IsTag;
            public string TagVersion;
        }

        private struct RenderItemData
        {
            public SVNRevisionNode Node;
            public string BranchName;
            public string BranchColor;
            public string ContextLabel;
            public bool ContextComputed;
            public NodeType Type;
            public bool IsBranchPoint;
            public GraphData.NodeInfo Details;
        }

        public GraphData CurrentGraphData => _graphData;
        public int RenderCount => _renderData?.Count ?? 0;
        public IReadOnlyList<SVNRevisionNode> SortedNodes => _sortedNodes;

        public IReadOnlyList<GameObject> InstantiatedItems
        {
            get
            {
                if (_virtualList?.ActiveItems == null)
                    return Array.Empty<GameObject>();

                var activeItems = _virtualList.ActiveItems;
                var result = new List<GameObject>(activeItems.Count);

                for (int i = 0; i < activeItems.Count; i++)
                {
                    if (activeItems[i] != null)
                        result.Add(activeItems[i].gameObject);
                }

                return result;
            }
        }

        public SVNRevGraph(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            InitVirtualList();
        }

        private bool InitVirtualList()
        {
            if (svnUI?.GraphContainer == null)
                return false;

            var containerObject = svnUI.GraphContainer.gameObject;

            if (_virtualList == null || _virtualList.gameObject != containerObject)
            {
                _virtualList = containerObject.GetComponent<SVNVirtualList>();
                if (_virtualList == null)
                    _virtualList = containerObject.AddComponent<SVNVirtualList>();
            }

            if (svnUI.GraphItemPrefab != null)
            {
                _virtualList.SetItemPrefab(svnUI.GraphItemPrefab);
            }
            else
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] svnUI.GraphItemPrefab is NULL!");
            }

            if (svnManager != null)
            {
                _virtualList.SetSVNManager(svnManager);
            }
            else
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] svnManager is NULL!");
            }

            // Zacznij budować pulę prefabów już teraz, po kilka na klatkę,
            // zamiast instancjonować wszystkie widoczne wiersze naraz
            // przy pierwszym RenderGraph.
            _virtualList.PrewarmPool();

            // Delegaty są metodami z kontrolą zakresu. Po ClearGraph albo
            // podczas recyklingu itemu nie wyrzucą IndexOutOfRange.
            _virtualList.GetNodeAtIndex = GetNodeAtIndex;
            _virtualList.GetBranchNameAtIndex = GetBranchNameAtIndex;
            _virtualList.GetBranchColorAtIndex = GetBranchColorAtIndex;
            _virtualList.GetContextLabelAtIndex = GetContextLabelAtIndex;
            _virtualList.GetNodeTypeAtIndex = GetNodeTypeAtIndex;
            _virtualList.GetIsBranchPointAtIndex = GetIsBranchPointAtIndex;
            _virtualList.GetDetailsAtIndex = GetDetailsAtIndex;

            return true;
        }

        private bool TryGetRenderData(int index, out RenderItemData data)
        {
            if (_renderData != null && index >= 0 && index < _renderData.Count)
            {
                data = _renderData[index];
                return true;
            }

            data = default;
            return false;
        }

        private SVNRevisionNode GetNodeAtIndex(int index)
        {
            return TryGetRenderData(index, out var data) ? data.Node : null;
        }

        private string GetBranchNameAtIndex(int index)
        {
            return TryGetRenderData(index, out var data) &&
                   !string.IsNullOrEmpty(data.BranchName)
                ? data.BranchName
                : "trunk";
        }

        private string GetBranchColorAtIndex(int index)
        {
            // Kolor jest walidowany raz w BuildRenderData, nie regexem
            // przy każdym ConfigureItem.
            return TryGetRenderData(index, out var data) &&
                   !string.IsNullOrEmpty(data.BranchColor)
                ? data.BranchColor
                : "#555555";
        }

        private string GetContextLabelAtIndex(int index)
        {
            if (!TryGetRenderData(index, out var data))
                return string.Empty;

            // Context label liczony leniwie, tylko dla wierszy, które
            // faktycznie trafiają na ekran, i cache'owany w renderData.
            // Wcześniej BuildRenderData robił to dla każdej rewizji,
            // razem z analizą message i changed paths.
            if (!data.ContextComputed)
            {
                data.ContextLabel = BuildContextLabel(data.Details, _graphData, data.Node);
                data.ContextComputed = true;

                if (index >= 0 && index < _renderData.Count)
                    _renderData[index] = data;
            }

            return data.ContextLabel ?? string.Empty;
        }

        private NodeType GetNodeTypeAtIndex(int index)
        {
            return TryGetRenderData(index, out var data)
                ? data.Type
                : NodeType.Unknown;
        }

        private bool GetIsBranchPointAtIndex(int index)
        {
            return TryGetRenderData(index, out var data) && data.IsBranchPoint;
        }

        private GraphData.NodeInfo GetDetailsAtIndex(int index)
        {
            if (TryGetRenderData(index, out var data))
                return data.Details;

            return new GraphData.NodeInfo
            {
                BranchName = "trunk",
                Type = NodeType.Unknown,
                MergeSource = string.Empty,
                ParentBranch = string.Empty
            };
        }

        public bool TryGetIndexByRevision(long revision, out int index)
        {
            return _indexByRevision.TryGetValue(revision, out index);
        }

        public bool TryGetNodeByRevision(long revision, out SVNRevisionNode node)
        {
            return _nodeByRevision.TryGetValue(revision, out node);
        }

        public SVNGraphItem FindItemByRevision(long revision)
        {
            if (_virtualList == null ||
                !_indexByRevision.TryGetValue(revision, out int index))
            {
                return null;
            }

            return _virtualList.FindItemByDataIndex(index);
        }

        public bool ScrollToRevision(long revision, bool instant = false)
        {
            if (_virtualList == null ||
                !_indexByRevision.TryGetValue(revision, out int index))
            {
                return false;
            }

            _virtualList.ScrollToIndex(index, instant);
            return true;
        }

        public void RenderGraph(List<SVNRevisionNode> nodes)
        {
            if (nodes == null || nodes.Count == 0)
            {
                SVNLogBridge.LogToOutput("[SVN] No revisions to render.");
                ClearGraph();
                return;
            }

            SVNLogBridge.LogToOutput(
                $"[SVN] RenderGraph: {nodes.Count} revisions. Analyzing...");

            var stopwatch = Stopwatch.StartNew();
            var data = SVNGraphRenderer.AnalyzeBranches(nodes);
            stopwatch.Stop();

            SVNLogBridge.LogToOutput(
                $"[SVN] AnalyzeBranches took {stopwatch.ElapsedMilliseconds}ms");

            if (data == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVN] Failed to analyze branches.");
                ClearGraph();
                return;
            }

            RenderGraphWithData(data, nodes);
        }

        public void RenderGraphWithData(GraphData graphData, List<SVNRevisionNode> nodes, bool preserveScrollState = false)
        {
            SVNLogBridge.LogToOutput(
                $"[SVNRevGraph] RenderGraphWithData called - nodes: {nodes?.Count}, graphData: {graphData != null}");

            if (graphData == null || nodes == null || nodes.Count == 0)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] No data to render!");
                ClearGraph();
                return;
            }

            if (svnUI?.GraphContainer == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] GraphContainer is NULL!");
                return;
            }

            if (!InitVirtualList() || _virtualList == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] VirtualList is NULL after init!");
                return;
            }

            var stopwatch = Stopwatch.StartNew();

            var sortedNodes = BuildSortedUniqueNodes(nodes);
            var renderData = BuildRenderData(
                sortedNodes,
                graphData,
                out var indexByRevision,
                out var nodeByRevision);

            stopwatch.Stop();

            if (renderData.Count == 0)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] Render data is empty!");
                ClearGraph();
                return;
            }

            // Najpierw podmień wszystkie dane i indeksy, dopiero potem
            // każ VirtualLiście konfigurować itemy przez delegaty.
            _renderDataVersion++;
            _sortedNodes = sortedNodes;
            _graphData = graphData;
            _renderData = renderData;

            _indexByRevision.Clear();
            foreach (var pair in indexByRevision)
                _indexByRevision[pair.Key] = pair.Value;

            _nodeByRevision.Clear();
            foreach (var pair in nodeByRevision)
                _nodeByRevision[pair.Key] = pair.Value;

            SVNLogBridge.LogToOutput(
                $"[SVNRevGraph] BuildRenderData took {stopwatch.ElapsedMilliseconds}ms, renderData count: {_renderData.Count}");

            // Odświeżenie po kolejnej paczce ścieżek: ta sama liczba
            // itemów, więc nie resetujemy scrolla ani rozwinięć.
            if (preserveScrollState && _virtualList.TotalItems == _renderData.Count)
                _virtualList.Refresh();
            else
                _virtualList.SetTotalItems(_renderData.Count);

            int activeCount = _virtualList.ActiveItems?.Count ?? 0;
            SVNLogBridge.LogToOutput(
                $"[SVNRevGraph] Render complete. {_renderData.Count} revisions, " +
                $"{_graphData.ColumnCount} branches. Visible items: {activeCount}");
        }

        private static List<SVNRevisionNode> BuildSortedUniqueNodes(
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

        private List<RenderItemData> BuildRenderData(
            List<SVNRevisionNode> nodes,
            GraphData graphData,
            out Dictionary<long, int> indexByRevision,
            out Dictionary<long, SVNRevisionNode> nodeByRevision)
        {
            var renderData = new List<RenderItemData>(nodes.Count);
            indexByRevision = new Dictionary<long, int>(nodes.Count);
            nodeByRevision = new Dictionary<long, SVNRevisionNode>(nodes.Count);

            var branchColorCache =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Jeden przebieg: details, kolor i oba indeksy.
            // Context label jest liczony leniwie w GetContextLabelAtIndex.
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (node == null)
                    continue;

                GraphData.NodeInfo details;

                if (graphData.NodeDetails == null ||
                    !graphData.NodeDetails.TryGetValue(node.Revision, out details))
                {
                    details = CreateDefaultDetails(node);
                }

                details = NormalizeDetails(details, node);

                if (graphData.NodeDetails != null)
                    graphData.NodeDetails[node.Revision] = details;

                string branchKey = details.BranchName ?? "trunk";
                if (!branchColorCache.TryGetValue(branchKey, out string branchColor))
                {
                    branchColor = "#555555";
                    if (graphData.BranchColors != null &&
                        graphData.BranchColors.TryGetValue(branchKey, out var color))
                    {
                        branchColor = ValidateHexColor(color, branchColor);
                    }

                    branchColorCache[branchKey] = branchColor;
                }

                int renderIndex = renderData.Count;

                renderData.Add(new RenderItemData
                {
                    Node = node,
                    BranchName = details.BranchName,
                    BranchColor = branchColor,
                    ContextLabel = null,
                    ContextComputed = false,
                    Type = details.Type,
                    IsBranchPoint = details.IsBranchPoint,
                    Details = details
                });

                indexByRevision[node.Revision] = renderIndex;
                nodeByRevision[node.Revision] = node;
            }

            return renderData;
        }

        private static GraphData.NodeInfo CreateDefaultDetails(SVNRevisionNode node)
        {
            var details = new GraphData.NodeInfo
            {
                BranchName = "trunk",
                Type = NodeType.Trunk,
                MergeSource = string.Empty,
                ParentBranch = string.Empty,
                IsBranchPoint = false,
                HasMergeInfoChange = node?.HasMergeInfoChange ?? false,
                CopyFromPath = node?.CopyFromPath ?? string.Empty,
                CopyFromRev = node?.CopyFromRev ?? 0
            };

            CountChangedPaths(node, ref details);
            return details;
        }

        private static GraphData.NodeInfo NormalizeDetails(
            GraphData.NodeInfo details,
            SVNRevisionNode node)
        {
            if (string.IsNullOrWhiteSpace(details.BranchName) ||
                string.Equals(details.BranchName, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                details.BranchName = "trunk";
                if (details.Type == NodeType.Unknown)
                    details.Type = NodeType.Trunk;
            }
            else
            {
                details.BranchName = details.BranchName.Trim();
            }

            details.MergeSource = details.MergeSource?.Trim() ?? string.Empty;
            details.ParentBranch = details.ParentBranch?.Trim() ?? string.Empty;
            details.CopyFromPath = details.CopyFromPath ?? node?.CopyFromPath ?? string.Empty;

            if (details.CopyFromRev <= 0 && node != null)
                details.CopyFromRev = node.CopyFromRev;

            if (node != null && node.HasMergeInfoChange)
                details.HasMergeInfoChange = true;

            details.AddedCount = Math.Max(0, details.AddedCount);
            details.ModifiedCount = Math.Max(0, details.ModifiedCount);
            details.DeletedCount = Math.Max(0, details.DeletedCount);
            details.ReplacedCount = Math.Max(0, details.ReplacedCount);
            details.ConflictedCount = Math.Max(0, details.ConflictedCount);
            details.OtherCount = Math.Max(0, details.OtherCount);

            int counted =
                details.AddedCount +
                details.ModifiedCount +
                details.DeletedCount +
                details.ReplacedCount +
                details.ConflictedCount +
                details.OtherCount;

            if (counted == 0 && node?.ChangedPaths != null && node.ChangedPaths.Count > 0)
            {
                CountChangedPaths(node, ref details);
                counted =
                    details.AddedCount +
                    details.ModifiedCount +
                    details.DeletedCount +
                    details.ReplacedCount +
                    details.ConflictedCount +
                    details.OtherCount;
            }

            details.ChangedFilesCount = Math.Max(
                Math.Max(0, details.ChangedFilesCount),
                counted);

            return details;
        }

        private static void CountChangedPaths(
            SVNRevisionNode node,
            ref GraphData.NodeInfo details)
        {
            if (node?.ChangedPaths == null)
                return;

            for (int i = 0; i < node.ChangedPaths.Count; i++)
            {
                string raw = node.ChangedPaths[i];
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                char status = GetChangedPathStatus(raw);

                switch (status)
                {
                    case 'A': details.AddedCount++; break;
                    case 'M': details.ModifiedCount++; break;
                    case 'D': details.DeletedCount++; break;
                    case 'R': details.ReplacedCount++; break;
                    case 'C': details.ConflictedCount++; break;
                    default: details.OtherCount++; break;
                }
            }
        }

        private static char GetChangedPathStatus(string raw)
        {
            string text = raw.TrimStart();
            if (text.Length < 2)
                return '?';

            char status = char.ToUpperInvariant(text[0]);
            if (!IsStatusChar(status))
                return '?';

            if (text[1] == ' ')
                return status;

            if (text.Length >= 3 && text[1] == '+' && text[2] == ' ')
                return status;

            return '?';
        }

        private static bool IsStatusChar(char status)
        {
            switch (status)
            {
                case 'A':
                case 'M':
                case 'D':
                case 'R':
                case 'C':
                case '?':
                case '!':
                case '~':
                    return true;
                default:
                    return false;
            }
        }

        private CommitAnalysis AnalyzeCommitMessage(
            SVNRevisionNode node,
            GraphData.NodeInfo details)
        {
            var analysis = new CommitAnalysis();
            string message = node?.Message ?? string.Empty;

            if (details.Type == NodeType.Tag)
            {
                analysis.IsTag = true;
                analysis.TagVersion = details.BranchName;
            }

            if (!string.IsNullOrEmpty(message))
            {
                if (ContainsIgnoreCase(message, "revert") ||
                    ContainsIgnoreCase(message, "undo"))
                {
                    var match = RevertRegex.Match(message);
                    if (match.Success)
                    {
                        analysis.IsRevert = true;
                        analysis.RevertedRevision = "r" + match.Groups[1].Value;
                    }
                }

                if (ContainsIgnoreCase(message, "cherry"))
                {
                    var match = CherryPickRegex.Match(message);
                    if (match.Success)
                    {
                        analysis.IsCherryPick = true;
                        analysis.CherryPickRevision = "r" + match.Groups[1].Value;
                    }
                }

                if (!analysis.IsTag &&
                    (ContainsIgnoreCase(message, "tag") ||
                     ContainsIgnoreCase(message, "release") ||
                     ContainsIgnoreCase(message, "version")))
                {
                    var match = TagRegex.Match(message);
                    if (match.Success)
                    {
                        analysis.IsTag = true;
                        analysis.TagVersion = match.Groups[1].Value;
                    }
                }
            }

            bool onlyPropsPaths = false;
            bool hasPaths = node?.ChangedPaths != null && node.ChangedPaths.Count > 0;

            if (hasPaths)
            {
                onlyPropsPaths = true;

                for (int i = 0; i < node.ChangedPaths.Count; i++)
                {
                    string path = ExtractChangedPath(node.ChangedPaths[i]);
                    if (string.IsNullOrEmpty(path))
                        continue;

                    if (!path.EndsWith(".svn/props", StringComparison.OrdinalIgnoreCase) &&
                        !path.EndsWith(".svn/entry", StringComparison.OrdinalIgnoreCase))
                    {
                        onlyPropsPaths = false;
                        break;
                    }
                }
            }

            bool messageMentionsProps =
                ContainsIgnoreCase(message, "externals") ||
                ContainsIgnoreCase(message, "svn:ignore") ||
                ContainsIgnoreCase(message, "needs-lock") ||
                ContainsIgnoreCase(message, "mergeinfo") ||
                ContainsIgnoreCase(message, "merge-info") ||
                ContainsIgnoreCase(message, "properties") ||
                ContainsIgnoreCase(message, "propset");

            analysis.HasPropsChange =
                details.HasMergeInfoChange ||
                onlyPropsPaths ||
                (!hasPaths && messageMentionsProps);

            if (analysis.HasPropsChange)
            {
                if (details.HasMergeInfoChange ||
                    ContainsIgnoreCase(message, "mergeinfo") ||
                    ContainsIgnoreCase(message, "merge-info"))
                {
                    analysis.PropsType = "merge-info";
                }
                else if (ContainsIgnoreCase(message, "externals"))
                {
                    analysis.PropsType = "externals";
                }
                else if (ContainsIgnoreCase(message, "ignore"))
                {
                    analysis.PropsType = "ignore";
                }
                else if (ContainsIgnoreCase(message, "needs-lock") ||
                         ContainsIgnoreCase(message, "lock"))
                {
                    analysis.PropsType = "lock";
                }
                else
                {
                    analysis.PropsType = "props";
                }
            }

            return analysis;
        }

        private static bool ContainsIgnoreCase(string text, string value)
        {
            return !string.IsNullOrEmpty(text) &&
                   text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractChangedPath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            string path = raw.Trim();

            if (path.Length >= 2 && IsStatusChar(char.ToUpperInvariant(path[0])) && path[1] == ' ')
                path = path.Substring(2).TrimStart();
            else if (path.Length >= 3 &&
                     IsStatusChar(char.ToUpperInvariant(path[0])) &&
                     path[1] == '+' &&
                     path[2] == ' ')
            {
                path = path.Substring(3).TrimStart();
            }

            int copyFromIndex = path.LastIndexOf(" (from ", StringComparison.OrdinalIgnoreCase);
            if (copyFromIndex > 0 && path.EndsWith(")", StringComparison.Ordinal))
                path = path.Substring(0, copyFromIndex).Trim();

            return path;
        }

        private string BuildContextLabel(
            GraphData.NodeInfo details,
            GraphData graphData,
            SVNRevisionNode node)
        {
            var analysis = AnalyzeCommitMessage(node, details);

            _sb.Clear();

            string typePart = string.Empty;
            string typeColor = "#CCCCCC";

            if (analysis.IsRevert)
            {
                typeColor = "#FF6666";
                typePart = "R:" + analysis.RevertedRevision;
            }
            else if (analysis.IsCherryPick)
            {
                typeColor = "#AA88FF";
                typePart = "C:" + analysis.CherryPickRevision;
            }
            else if (details.IsBranchPoint)
            {
                typeColor = GetBranchColor(graphData, details.ParentBranch, "#55FF55");
                typePart = "B:" + (string.IsNullOrEmpty(details.ParentBranch)
                    ? "branch"
                    : details.ParentBranch);

                if (details.CopyFromRev > 0)
                    typePart += "@r" + details.CopyFromRev.ToString(CultureInfo.InvariantCulture);
            }
            else if (!string.IsNullOrEmpty(details.MergeSource))
            {
                typeColor = GetBranchColor(graphData, details.MergeSource, "#FF88FF");
                typePart = "I:" + details.MergeSource;
            }
            else if (analysis.IsTag)
            {
                typeColor = GetBranchColor(graphData, details.BranchName, "#FFFFFF");
                typePart = "T:" + (string.IsNullOrEmpty(analysis.TagVersion)
                    ? details.BranchName
                    : analysis.TagVersion);
            }
            else if (details.HasMergeInfoChange)
            {
                typeColor = "#FFAA00";
                typePart = "M:merge-info";
            }
            else if (analysis.HasPropsChange)
            {
                typeColor = "#88AACC";
                typePart = "P:" + (analysis.PropsType ?? "props");
            }

            if (!string.IsNullOrEmpty(typePart))
            {
                _sb.Append("<color=")
                   .Append(ValidateHexColor(typeColor, "#CCCCCC"))
                   .Append("><b>")
                   .Append(EscapeTmp(typePart))
                   .Append("</b></color>");
            }

            int countedFiles =
                details.AddedCount +
                details.ModifiedCount +
                details.DeletedCount +
                details.ReplacedCount +
                details.ConflictedCount +
                details.OtherCount;

            int totalFiles = Math.Max(details.ChangedFilesCount, countedFiles);

            if (totalFiles > 0)
            {
                if (_sb.Length > 0)
                    _sb.Append(" <color=#555555>|</color> ");

                _sb.Append("<size=85%>");

                if (details.AddedCount > 0)
                    _sb.Append("<color=#55FF55>+</color>").Append(details.AddedCount).Append(' ');
                if (details.ModifiedCount > 0)
                    _sb.Append("<color=#FFFF55>~</color>").Append(details.ModifiedCount).Append(' ');
                if (details.DeletedCount > 0)
                    _sb.Append("<color=#FF9900>-</color>").Append(details.DeletedCount).Append(' ');
                if (details.ReplacedCount > 0)
                    _sb.Append("<color=#FFAAFF>R</color>").Append(details.ReplacedCount).Append(' ');
                if (details.ConflictedCount > 0)
                    _sb.Append("<color=#FF5555>C</color>").Append(details.ConflictedCount).Append(' ');
                if (details.OtherCount > 0)
                    _sb.Append("<color=#BBBBBB>?</color>").Append(details.OtherCount).Append(' ');

                _sb.Append("<color=#888888>(")
                   .Append(totalFiles)
                   .Append(")</color></size>");
            }
            else if (_sb.Length == 0)
            {
                _sb.Append("<size=85%><color=#666666>no changes</color></size>");
            }

            return _sb.ToString();
        }

        private static string GetBranchColor(
            GraphData graphData,
            string branchName,
            string fallback)
        {
            if (graphData?.BranchColors != null &&
                !string.IsNullOrEmpty(branchName) &&
                graphData.BranchColors.TryGetValue(branchName, out var color))
            {
                return ValidateHexColor(color, fallback);
            }

            return fallback;
        }

        private static string ValidateHexColor(string color, string fallback)
        {
            return !string.IsNullOrEmpty(color) && HexColorRegex.IsMatch(color.Trim())
                ? color.Trim()
                : fallback;
        }

        private static string EscapeTmp(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
                return text;

            return text
                .Replace("<", "<noparse><</noparse>")
                .Replace(">", "<noparse>></noparse>");
        }

        public void ClearGraph()
        {
            _renderDataVersion++;

            if (_virtualList == null)
                InitVirtualList();

            _virtualList?.Clear();

            _sortedNodes = new List<SVNRevisionNode>();
            _graphData = null;
            _renderData = new List<RenderItemData>();
            _indexByRevision.Clear();
            _nodeByRevision.Clear();
        }

        public void CollapseAll()
        {
            SetVisibleItemsExpanded(false);
        }

        public void ExpandAll()
        {
            SetVisibleItemsExpanded(true);
        }

        public void CollapseVisible()
        {
            SetVisibleItemsExpanded(false);
        }

        public void ExpandVisible()
        {
            SetVisibleItemsExpanded(true);
        }

        private void SetVisibleItemsExpanded(bool expanded)
        {
            if (_virtualList?.ActiveItems == null)
                return;

            var activeItems = _virtualList.ActiveItems;

            for (int i = 0; i < activeItems.Count; i++)
            {
                if (activeItems[i] != null)
                    activeItems[i].SetExpanded(expanded);
            }
        }

        public void ExportHistoryToTxt()
        {
            if (_renderData == null || _renderData.Count == 0)
            {
                SVNLogBridge.LogErrorToOutput("[SVN] Graph is empty.");
                return;
            }

            if (svnManager == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVN] SVNManager is NULL.");
                return;
            }

            var authorStats =
                new Dictionary<string, (int Commits, int FileChanges)>(
                    StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < _renderData.Count; i++)
            {
                var node = _renderData[i].Node;
                string author = string.IsNullOrWhiteSpace(node?.Author)
                    ? "Unknown"
                    : node.Author;
                int changes = node?.ChangedPaths?.Count ?? 0;

                authorStats[author] = authorStats.TryGetValue(author, out var current)
                    ? (current.Commits + 1, current.FileChanges + changes)
                    : (1, changes);
            }

            var builder = new StringBuilder(Math.Max(4096, _renderData.Count * 256));

            builder.AppendLine("=== SVN REVISION HISTORY REPORT ===");
            builder.AppendLine(
                "Generated: " +
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            builder.AppendLine("Total Revisions: " + _renderData.Count);
            builder.AppendLine("===================================");
            builder.AppendLine();
            builder.AppendLine("=== AUTHOR STATISTICS ===");

            var sortedAuthors =
                new List<KeyValuePair<string, (int Commits, int FileChanges)>>(authorStats);

            sortedAuthors.Sort((a, b) =>
                b.Value.Commits != a.Value.Commits
                    ? b.Value.Commits.CompareTo(a.Value.Commits)
                    : string.Compare(a.Key, b.Key, StringComparison.Ordinal));

            for (int i = 0; i < sortedAuthors.Count; i++)
            {
                var pair = sortedAuthors[i];
                builder.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    " {0,-25} | Commits: {1,-6} | Files: {2,-6}",
                    pair.Key,
                    pair.Value.Commits,
                    pair.Value.FileChanges));
            }

            builder.AppendLine("==============================");
            builder.AppendLine();

            for (int i = 0; i < _renderData.Count; i++)
            {
                var renderData = _renderData[i];
                var node = renderData.Node;
                var details = renderData.Details;

                builder.Append("[r")
                       .Append(node?.Revision ?? 0)
                       .AppendLine("]");
                builder.Append("Author: ").AppendLine(node?.Author ?? "Unknown");
                builder.Append("Date: ").AppendLine(node?.Date ?? string.Empty);
                builder.Append("Branch: [").Append(renderData.BranchName).AppendLine("]");
                builder.Append("Message: ").AppendLine(node?.Message ?? string.Empty);
                builder.Append("Changes summary: ")
                       .Append(details.AddedCount).Append("A ")
                       .Append(details.ModifiedCount).Append("M ")
                       .Append(details.DeletedCount).Append("D ")
                       .Append(details.ReplacedCount).Append("R ")
                       .Append(details.ConflictedCount).Append("C ")
                       .Append(details.OtherCount).AppendLine("?");

                if (node?.ChangedPaths != null && node.ChangedPaths.Count > 0)
                {
                    builder.AppendLine("Changes:");

                    for (int j = 0; j < node.ChangedPaths.Count; j++)
                    {
                        builder.Append(" ")
                               .AppendLine(node.ChangedPaths[j] ?? string.Empty);
                    }
                }

                builder.AppendLine("-----------------------------------");
            }

            var external = svnManager.GetModule<SVNExternal>();
            if (external == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVN] SVNExternal module is NULL.");
                return;
            }

            external.SaveHistoryToFile(builder.ToString());
        }
    }
}