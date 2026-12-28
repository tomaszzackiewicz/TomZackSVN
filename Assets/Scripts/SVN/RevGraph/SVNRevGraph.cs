using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    public class SVNRevGraph : SVNBase
    {
        private static readonly Regex HtmlTagRegex = new Regex("<.*?>", RegexOptions.Compiled);
        private static readonly StringBuilder SharedSb = new StringBuilder(512);

        // Regex do analizy message
        private static readonly Regex RevertRegex = new Regex(
            @"(?:revert(?:ing|ed)?)\s+(?:revision\s+)?r?(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CherryPickRegex = new Regex(
            @"cherry[-\s]?pick(?:ed)?\s+(?:revision\s+)?r?(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TagRegex = new Regex(
            @"(?:tag|release|version)\s*:?\s*([v\d][\w\.\-]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private SVNVirtualList _virtualList;

        private List<SVNRevisionNode> _sortedNodes;
        private GraphData _graphData;
        private List<RenderItemData> _renderData;

        // Analiza commit message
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
            public NodeType Type;
            public bool IsBranchPoint;
            public GraphData.NodeInfo Details;
        }

        public GraphData CurrentGraphData => _graphData;

        public IReadOnlyList<GameObject> InstantiatedItems
        {
            get
            {
                if (_virtualList == null || _virtualList.ActiveItems == null)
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

        private void InitVirtualList()
        {
            if (_virtualList != null || svnUI?.GraphContainer == null) return;

            _virtualList = svnUI.GraphContainer.GetComponent<SVNVirtualList>();
            if (_virtualList == null)
                _virtualList = svnUI.GraphContainer.gameObject.AddComponent<SVNVirtualList>();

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

            _virtualList.GetNodeAtIndex = i => _renderData[i].Node;
            _virtualList.GetBranchNameAtIndex = i => _renderData[i].BranchName;
            _virtualList.GetBranchColorAtIndex = i => _renderData[i].BranchColor;
            _virtualList.GetContextLabelAtIndex = i => _renderData[i].ContextLabel;
            _virtualList.GetNodeTypeAtIndex = i => _renderData[i].Type;
            _virtualList.GetIsBranchPointAtIndex = i => _renderData[i].IsBranchPoint;
            _virtualList.GetDetailsAtIndex = i => _renderData[i].Details;

            SVNLogBridge.LogToOutput($"[SVNRevGraph] VirtualList initialized successfully");
        }

        public void RenderGraph(List<SVNRevisionNode> nodes)
        {
            if (nodes == null || nodes.Count == 0)
            {
                SVNLogBridge.LogToOutput("[SVN] No revisions to render.");
                return;
            }

            SVNLogBridge.LogToOutput($"[SVN] RenderGraph: {nodes.Count} revisions. Analyzing...");

            var sw = Stopwatch.StartNew();
            var data = SVNGraphRenderer.AnalyzeBranches(nodes);
            SVNLogBridge.LogToOutput($"[SVN] AnalyzeBranches took {sw.ElapsedMilliseconds}ms");

            if (data == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVN] Failed to analyze branches.");
                return;
            }

            RenderGraphWithData(data, nodes);
        }

        public void RenderGraphWithData(GraphData graphData, List<SVNRevisionNode> nodes)
        {
            SVNLogBridge.LogToOutput($"[SVNRevGraph] RenderGraphWithData called - nodes: {nodes?.Count}, graphData: {graphData != null}");

            if (graphData == null || nodes == null || nodes.Count == 0)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] No data to render!");
                return;
            }
            if (svnUI?.GraphContainer == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] GraphContainer is NULL!");
                return;
            }

            InitVirtualList();
            SVNLogBridge.LogToOutput($"[SVNRevGraph] VirtualList initialized: {_virtualList != null}");

            if (_virtualList == null)
            {
                SVNLogBridge.LogErrorToOutput("[SVNRevGraph] VirtualList is NULL after init!");
                return;
            }

            var sw = Stopwatch.StartNew();

            _sortedNodes = new List<SVNRevisionNode>(nodes);
            _sortedNodes.Sort((a, b) => b.Revision.CompareTo(a.Revision));

            _graphData = graphData;
            _renderData = BuildRenderData(_sortedNodes, graphData);

            SVNLogBridge.LogToOutput($"[SVNRevGraph] BuildRenderData took {sw.ElapsedMilliseconds}ms, renderData count: {_renderData.Count}");

            _virtualList.SetTotalItems(_renderData.Count);

            SVNLogBridge.LogToOutput($"[SVNRevGraph] Render complete. {_renderData.Count} revisions, " +
                                     $"{_graphData.ColumnCount} branches. " +
                                     $"Visible items: {_virtualList.ActiveItems.Count}");
        }

        private List<RenderItemData> BuildRenderData(List<SVNRevisionNode> nodes, GraphData graphData)
        {
            var renderData = new List<RenderItemData>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = nodes[i];
                if (!graphData.NodeDetails.TryGetValue(node.Revision, out var details))
                    continue;

                if (details.BranchName == "unknown")
                {
                    details.BranchName = "trunk";
                    details.Type = NodeType.Trunk;
                    graphData.NodeDetails[node.Revision] = details;
                }

                renderData.Add(new RenderItemData
                {
                    Node = node,
                    BranchName = details.BranchName,
                    BranchColor = graphData.BranchColors.TryGetValue(details.BranchName, out var c) ? c : "#555555",
                    ContextLabel = BuildContextLabel(details, graphData, node),
                    Type = details.Type,
                    IsBranchPoint = details.IsBranchPoint,
                    Details = details
                });
            }
            return renderData;
        }

        // Analizuje message commita i wyciąga dodatkowe informacje
        private CommitAnalysis AnalyzeCommitMessage(SVNRevisionNode node)
        {
            var analysis = new CommitAnalysis();
            string msg = node?.Message ?? "";
            if (string.IsNullOrEmpty(msg)) return analysis;

            string lower = msg.ToLowerInvariant();

            // 1. Revert: "Revert r275", "Reverting r275", "Revert of r275"
            var revertMatch = RevertRegex.Match(msg);
            if (revertMatch.Success)
            {
                analysis.IsRevert = true;
                analysis.RevertedRevision = "r" + revertMatch.Groups[1].Value;
            }

            // 2. Cherry-pick: "Cherry-pick r280", "Cherry picked r280"
            var cpMatch = CherryPickRegex.Match(msg);
            if (cpMatch.Success)
            {
                analysis.IsCherryPick = true;
                analysis.CherryPickRevision = "r" + cpMatch.Groups[1].Value;
            }

            // 3. Zmiany właściwości (bez plików lub tylko .svn/props)
            if (node.ChangedPaths != null && node.ChangedPaths.Count > 0)
            {
                bool onlyProps = true;
                foreach (string path in node.ChangedPaths)
                {
                    string p = path.Trim();
                    if (p.Length >= 2 && p[1] == ' ') p = p.Substring(2).Trim();
                    int fromIdx = p.IndexOf(" (from ");
                    if (fromIdx > 0) p = p.Substring(0, fromIdx).Trim();

                    if (!p.EndsWith(".svn/props", StringComparison.OrdinalIgnoreCase) &&
                        !p.EndsWith(".svn/entry", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(p))
                    {
                        onlyProps = false;
                        break;
                    }
                }
                analysis.HasPropsChange = onlyProps;

                if (lower.Contains("externals")) analysis.PropsType = "externals";
                else if (lower.Contains("ignore")) analysis.PropsType = "ignore";
                else if (lower.Contains("needs-lock") || lower.Contains("lock")) analysis.PropsType = "lock";
                else analysis.PropsType = "props";
            }

            // 4. Tag/Release
            var tagMatch = TagRegex.Match(msg);
            if (tagMatch.Success)
            {
                analysis.IsTag = true;
                analysis.TagVersion = tagMatch.Groups[1].Value;
            }

            return analysis;
        }

        // Bogaty, jednoliniowy context label
        private string BuildContextLabel(GraphData.NodeInfo details, GraphData graphData, SVNRevisionNode node)
        {
            var analysis = AnalyzeCommitMessage(node);

            SharedSb.Clear();

            // === CZĘŚĆ 1: Typ operacji ===
            string typePart = "";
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
                typeColor = graphData.BranchColors.TryGetValue(details.ParentBranch, out var c) ? c : "#55FF55";
                typePart = "B:" + details.ParentBranch;
                if (details.CopyFromRev > 0) typePart += "@r" + details.CopyFromRev;
            }
            else if (!string.IsNullOrEmpty(details.MergeSource))
            {
                typeColor = graphData.BranchColors.TryGetValue(details.MergeSource, out var c) ? c : "#FF88FF";
                typePart = "I:" + details.MergeSource;
            }
            else if (analysis.IsTag)
            {
                typeColor = graphData.BranchColors.TryGetValue(details.BranchName, out var c) ? c : "#FFFFFF";
                typePart = "T:" + (analysis.TagVersion ?? details.BranchName);
            }
            else if (details.HasMergeInfoChange)
            {
                typeColor = "#FFAA00";
                typePart = "M:merge-info";
            }
            else if (analysis.HasPropsChange)
            {
                typeColor = "#88AACC";
                typePart = "P:" + analysis.PropsType;
            }

            if (!string.IsNullOrEmpty(typePart))
            {
                SharedSb.Append("<color=").Append(typeColor).Append("><b>").Append(typePart).Append("</b></color>");
            }

            // === CZĘŚĆ 2: Separator i statystyki plików ===
            int totalFiles = details.AddedCount + details.ModifiedCount + details.DeletedCount;

            if (totalFiles > 0)
            {
                if (SharedSb.Length > 0) SharedSb.Append(" <color=#555555>|</color> ");
                SharedSb.Append("<size=85%>");
                if (details.AddedCount > 0)
                    SharedSb.Append("<color=#55FF55>+</color>").Append(details.AddedCount).Append(" ");
                if (details.ModifiedCount > 0)
                    SharedSb.Append("<color=#FFFF55>~</color>").Append(details.ModifiedCount).Append(" ");
                if (details.DeletedCount > 0)
                    SharedSb.Append("<color=#FF9900>-</color>").Append(details.DeletedCount);
                SharedSb.Append(" <color=#888888>(").Append(totalFiles).Append(")</color>");
                SharedSb.Append("</size>");
            }
            else if (SharedSb.Length == 0)
            {
                // Brak typu i brak plików - pusty commit
                SharedSb.Append("<size=85%><color=#666666>no changes</color></size>");
            }
            else if (analysis.HasPropsChange && totalFiles == 0)
            {
                // Typ to props, ale nie pokazaliśmy statystyk - dodaj info o props
                SharedSb.Append(" <color=#555555>|</color> <size=85%><color=#88AACC>props</color></size>");
            }

            return SharedSb.ToString();
        }

        public void ClearGraph()
        {
            _virtualList?.Clear();
            _sortedNodes = null;
            _graphData = null;
            _renderData = null;
        }

        public void CollapseAll()
        {
            if (_virtualList == null) return;
            for (int i = 0; i < _virtualList.ActiveItems.Count; i++)
                if (_virtualList.ActiveItems[i] != null)
                    _virtualList.ActiveItems[i].SetExpanded(false);
        }

        public void ExpandAll()
        {
            if (_virtualList == null) return;
            for (int i = 0; i < _virtualList.ActiveItems.Count; i++)
                if (_virtualList.ActiveItems[i] != null)
                    _virtualList.ActiveItems[i].SetExpanded(true);
        }

        public void ExportHistoryToTxt()
        {
            if (_renderData == null || _renderData.Count == 0)
            {
                SVNLogBridge.LogErrorToOutput("[SVN] Graph is empty.");
                return;
            }

            var authorStats = new Dictionary<string, (int Commits, int FileChanges)>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _renderData.Count; i++)
            {
                var node = _renderData[i].Node;
                string author = string.IsNullOrWhiteSpace(node?.Author) ? "Unknown" : node.Author;
                int changes = node?.ChangedPaths?.Count ?? 0;
                authorStats[author] = authorStats.TryGetValue(author, out var cur)
                    ? (cur.Commits + 1, cur.FileChanges + changes)
                    : (1, changes);
            }

            SharedSb.Clear();
            SharedSb.AppendLine("=== SVN REVISION HISTORY REPORT ===");
            SharedSb.AppendLine("Generated: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            SharedSb.AppendLine("Total Revisions: " + _renderData.Count);
            SharedSb.AppendLine("===================================").AppendLine();
            SharedSb.AppendLine("=== AUTHOR STATISTICS ===");

            var sorted = new List<KeyValuePair<string, (int Commits, int FileChanges)>>(authorStats);
            sorted.Sort((a, b) => b.Value.Commits != a.Value.Commits
                ? b.Value.Commits.CompareTo(a.Value.Commits)
                : string.Compare(a.Key, b.Key, StringComparison.Ordinal));

            foreach (var kvp in sorted)
                SharedSb.AppendLine(string.Format(" {0,-25} | Commits: {1,-6} | Files: {2,-6}",
                                                  kvp.Key, kvp.Value.Commits, kvp.Value.FileChanges));

            SharedSb.AppendLine("==============================").AppendLine();

            foreach (var rd in _renderData)
            {
                var node = rd.Node;
                SharedSb.Append("[r").Append(node.Revision).AppendLine("]");
                SharedSb.Append("Author: ").AppendLine(node.Author ?? "Unknown");
                SharedSb.Append("Branch: [").Append(rd.BranchName).AppendLine("]");
                SharedSb.Append("Message: ").AppendLine(node.Message ?? "");

                if (node.ChangedPaths != null && node.ChangedPaths.Count > 0)
                {
                    SharedSb.AppendLine("Changes:");
                    for (int j = 0; j < node.ChangedPaths.Count; j++)
                        SharedSb.Append(" ").AppendLine(HtmlTagRegex.Replace(node.ChangedPaths[j], ""));
                }
                SharedSb.AppendLine("-----------------------------------");
            }

            svnManager.GetModule<SVNExternal>()?.SaveHistoryToFile(SharedSb.ToString());
        }
    }
}