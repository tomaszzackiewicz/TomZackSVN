using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace SVN.Core
{
    public static class SVNGraphRenderer
    {
        private const string COLOR_TRUNK = "#3B82F6";
        private const string TRUNK_NAME = "trunk";

        private static readonly Regex BranchInMessageRegex = new Regex(
            @"(?:^|[\s/])branches/([^/\s,;:\)\]\}]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex TagInMessageRegex = new Regex(
            @"(?:^|[\s/])tags/([^/\s,;:\)\]\}]+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex MergeMessageRegex = new Regex(
            @"\b(merge|merged|merging|reintegrate|reintegrated|reintegrating)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private struct PathLocation
        {
            public string Name;
            public NodeType Type;
            public bool IsRoot;
        }

        private struct ParsedChangedPath
        {
            public char Status;
            public string Path;
            public string CopyFromPath;
            public long CopyFromRev;
            public bool HasLocation;
            public PathLocation Location;
        }

        private sealed class BranchVote
        {
            public string Name;
            public NodeType Type;
            public int Count;
            public int RootCount;
            public int RootCreationCount;
            public int FirstIndex;
            public string RootCopyFromPath;
            public long RootCopyFromRev;
        }

        private struct NodePathAnalysis
        {
            public BranchInfo Info;
            public int ChangedFilesCount;
            public int AddedCount;
            public int ModifiedCount;
            public int DeletedCount;
            public int ReplacedCount;
            public int ConflictedCount;
            public int OtherCount;
            public bool HasRootPath;
            public string RootCopyFromPath;
            public long RootCopyFromRev;
            public string FirstUnrecognizedPath;
        }

        private struct MergeCandidate
        {
            public string Source;
            public NodeType SourceType;
            public string Target;
            public long Revision;
        }

        #region Public API

        public static GraphData AnalyzeBranches(List<SVNRevisionNode> nodes)
        {
            if (nodes == null || nodes.Count == 0)
                return null;

            var data = new GraphData();
            int nextCol = 1;

            data.LaneMap[TRUNK_NAME] = 0;
            data.BranchTypes[TRUNK_NAME] = NodeType.Trunk;

            var order = new List<int>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
                order.Add(i);

            order.Sort((a, b) =>
            {
                var nodeA = nodes[a];
                var nodeB = nodes[b];

                if (nodeA == null && nodeB == null) return a.CompareTo(b);
                if (nodeA == null) return 1;
                if (nodeB == null) return -1;

                int byRevision = nodeA.Revision.CompareTo(nodeB.Revision);
                return byRevision != 0 ? byRevision : a.CompareTo(b);
            });

            int unknownCount = 0;
            long unknownExampleRevision = 0;
            string unknownExamplePath = null;

            var branchPointAssigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mergeCandidates = new List<MergeCandidate>();

            for (int orderIndex = 0; orderIndex < order.Count; orderIndex++)
            {
                var node = nodes[order[orderIndex]];
                if (node == null)
                    continue;

                var analysis = AnalyzeChangedPaths(node);
                var info = analysis.Info;

                if (info.Type == NodeType.Unknown || string.IsNullOrEmpty(info.Name))
                {
                    if (analysis.ChangedFilesCount > 0)
                    {
                        unknownCount++;
                        if (unknownExamplePath == null)
                        {
                            unknownExampleRevision = node.Revision;
                            unknownExamplePath = analysis.FirstUnrecognizedPath ?? string.Empty;
                        }
                    }

                    info = BranchInfo.Trunk;
                }

                bool isFirstActualRevision =
                    !data.BranchFirstRev.TryGetValue(info.Name, out long existingFirst) ||
                    node.Revision < existingFirst;

                if (!data.LaneMap.ContainsKey(info.Name))
                    data.LaneMap[info.Name] = nextCol++;

                if (!data.BranchTypes.ContainsKey(info.Name))
                    data.BranchTypes[info.Name] = info.Type;

                if (isFirstActualRevision)
                    data.BranchFirstRev[info.Name] = node.Revision;

                if (!data.BranchLastRev.TryGetValue(info.Name, out long existingLast) ||
                    node.Revision > existingLast)
                {
                    data.BranchLastRev[info.Name] = node.Revision;
                }

                var nodeInfo = new GraphData.NodeInfo
                {
                    BranchName = info.Name,
                    Type = info.Type,
                    IsBranchPoint = false,
                    MergeSource = null,
                    ParentBranch = TRUNK_NAME,
                    ChangedFilesCount = analysis.ChangedFilesCount,
                    AddedCount = analysis.AddedCount,
                    ModifiedCount = analysis.ModifiedCount,
                    DeletedCount = analysis.DeletedCount,
                    ReplacedCount = analysis.ReplacedCount,
                    ConflictedCount = analysis.ConflictedCount,
                    OtherCount = analysis.OtherCount,
                    HasMergeInfoChange = node.HasMergeInfoChange,
                    CopyFromPath = node.CopyFromPath,
                    CopyFromRev = node.CopyFromRev
                };

                bool looksLikeCreation =
                    analysis.HasRootPath ||
                    !string.IsNullOrEmpty(analysis.RootCopyFromPath) ||
                    !string.IsNullOrEmpty(node.CopyFromPath);

                if (info.Type != NodeType.Trunk &&
                    isFirstActualRevision &&
                    looksLikeCreation &&
                    branchPointAssigned.Add(info.Name))
                {
                    nodeInfo.IsBranchPoint = true;

                    string copyFromPath = !string.IsNullOrEmpty(analysis.RootCopyFromPath)
                        ? analysis.RootCopyFromPath
                        : node.CopyFromPath;

                    string parent = ExtractBranch(copyFromPath);
                    if (string.IsNullOrEmpty(parent))
                        parent = DetectBranchParent(node, info.Name);

                    if (string.IsNullOrEmpty(parent) ||
                        string.Equals(parent, info.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        parent = TRUNK_NAME;
                    }

                    nodeInfo.ParentBranch = parent;
                    data.BranchParent[info.Name] = parent;
                }

                if (IsMergeCommit(node))
                {
                    string source = DetectMergeSourceInternal(
                        node,
                        info.Name,
                        data.LaneMap.Keys,
                        out NodeType sourceType);

                    if (!string.IsNullOrEmpty(source) &&
                        !string.Equals(source, info.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        nodeInfo.MergeSource = source;

                        if (!data.LaneMap.ContainsKey(source))
                        {
                            data.LaneMap[source] = nextCol++;
                            data.BranchTypes[source] = sourceType;
                        }

                        if (!data.BranchLastRev.ContainsKey(source))
                            data.BranchLastRev[source] = node.Revision;

                        mergeCandidates.Add(new MergeCandidate
                        {
                            Source = source,
                            SourceType = sourceType,
                            Target = info.Name,
                            Revision = node.Revision
                        });
                    }
                }

                data.NodeDetails[node.Revision] = nodeInfo;
            }

            for (int i = 0; i < mergeCandidates.Count; i++)
            {
                var candidate = mergeCandidates[i];

                if (candidate.SourceType != NodeType.Branch)
                    continue;

                if (!string.Equals(candidate.Target, TRUNK_NAME, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (data.BranchLastRev.TryGetValue(candidate.Source, out long sourceLast) &&
                    sourceLast <= candidate.Revision)
                {
                    data.MergedBranches.Add(candidate.Source);
                }
            }

            data.ColumnCount = nextCol;
            data.ColumnToBranch = new string[nextCol];
            foreach (var kv in data.LaneMap)
            {
                if (kv.Value >= 0 && kv.Value < nextCol)
                    data.ColumnToBranch[kv.Value] = kv.Key;
            }

            foreach (var branch in data.LaneMap.Keys)
            {
                data.BranchColors[branch] =
                    string.Equals(branch, TRUNK_NAME, StringComparison.OrdinalIgnoreCase)
                        ? COLOR_TRUNK
                        : StableBranchColor(branch);
            }

            if (unknownCount > 0)
            {
                SVNLogBridge.LogToOutput(
                    $"<color=#FFAA00>[SVN Branch Parser] {unknownCount} revisions mapped to 'trunk' " +
                    $"(unrecognized paths). Example r{unknownExampleRevision}: '{unknownExamplePath}'</color>");
            }

            return data;
        }

        public static string DetectMergeSource(
            SVNRevisionNode node,
            string currentBranch,
            ICollection<string> known)
        {
            return DetectMergeSourceInternal(node, currentBranch, known, out _);
        }

        public static BranchInfo GetBranchInfo(SVNRevisionNode node)
        {
            if (node == null)
                return BranchInfo.Unknown;

            return AnalyzeChangedPaths(node).Info;
        }

        public static bool IsMergeCommit(SVNRevisionNode node)
        {
            if (node == null)
                return false;

            if (node.HasMergeInfoChange)
                return true;

            return !string.IsNullOrEmpty(node.Message) &&
                   MergeMessageRegex.IsMatch(node.Message);
        }

        public static bool WordContains(string text, string word)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(word))
                return false;

            int idx = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                bool left = idx == 0 || !IsWordChar(text[idx - 1]);
                int rightIndex = idx + word.Length;
                bool right = rightIndex >= text.Length || !IsWordChar(text[rightIndex]);

                if (left && right)
                    return true;

                idx = text.IndexOf(word, idx + 1, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        #endregion

        #region Merge source

        private static string DetectMergeSourceInternal(
            SVNRevisionNode node,
            string currentBranch,
            ICollection<string> known,
            out NodeType sourceType)
        {
            sourceType = NodeType.Branch;

            if (node == null || string.IsNullOrEmpty(node.Message))
                return null;

            string msg = node.Message;

            if (!string.Equals(currentBranch, TRUNK_NAME, StringComparison.OrdinalIgnoreCase) &&
                (ContainsPhrase(msg, "from trunk") ||
                 ContainsPhrase(msg, "merge trunk") ||
                 ContainsPhrase(msg, "merged trunk") ||
                 ContainsPhrase(msg, "merging trunk") ||
                 ContainsPhrase(msg, "trunk into")))
            {
                sourceType = NodeType.Trunk;
                return TRUNK_NAME;
            }

            var knownBranches = new List<string>();
            if (known != null)
            {
                foreach (string branch in known)
                {
                    if (string.IsNullOrEmpty(branch))
                        continue;

                    if (string.Equals(branch, currentBranch, StringComparison.OrdinalIgnoreCase))
                        continue;

                    knownBranches.Add(branch);
                }
            }

            knownBranches.Sort((a, b) =>
            {
                int byLength = b.Length.CompareTo(a.Length);
                return byLength != 0
                    ? byLength
                    : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });

            for (int i = 0; i < knownBranches.Count; i++)
            {
                string branch = knownBranches[i];

                if (ContainsPhrase(msg, "branches/" + branch) ||
                    ContainsPhrase(msg, "branch " + branch))
                {
                    sourceType = NodeType.Branch;
                    return branch;
                }

                if (ContainsPhrase(msg, "tags/" + branch) ||
                    ContainsPhrase(msg, "tag " + branch))
                {
                    sourceType = NodeType.Tag;
                    return branch;
                }
            }

            var branchMatch = BranchInMessageRegex.Match(msg);
            if (branchMatch.Success)
            {
                string source = TrimMessageBranchName(branchMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(source) &&
                    !string.Equals(source, currentBranch, StringComparison.OrdinalIgnoreCase))
                {
                    sourceType = NodeType.Branch;
                    return source;
                }
            }

            var tagMatch = TagInMessageRegex.Match(msg);
            if (tagMatch.Success)
            {
                string source = TrimMessageBranchName(tagMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(source) &&
                    !string.Equals(source, currentBranch, StringComparison.OrdinalIgnoreCase))
                {
                    sourceType = NodeType.Tag;
                    return source;
                }
            }

            for (int i = 0; i < knownBranches.Count; i++)
            {
                string branch = knownBranches[i];

                if (ContainsPhrase(msg, "from " + branch) ||
                    ContainsPhrase(msg, branch + " into") ||
                    ContainsPhrase(msg, "merge " + branch) ||
                    ContainsPhrase(msg, "merged " + branch) ||
                    ContainsPhrase(msg, "merging " + branch) ||
                    ContainsPhrase(msg, "reintegrate " + branch) ||
                    ContainsPhrase(msg, "reintegrated " + branch))
                {
                    sourceType = string.Equals(branch, TRUNK_NAME, StringComparison.OrdinalIgnoreCase)
                        ? NodeType.Trunk
                        : NodeType.Branch;
                    return branch;
                }
            }

            return null;
        }

        private static string TrimMessageBranchName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            return name.Trim().TrimEnd('.', ',', ';', ':', ')', ']', '}');
        }

        private static bool ContainsPhrase(string text, string phrase)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(phrase))
                return false;

            int idx = text.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                bool left = idx == 0 || !IsWordChar(text[idx - 1]);
                int rightIndex = idx + phrase.Length;
                bool right = rightIndex >= text.Length || !IsWordChar(text[rightIndex]);

                if (left && right)
                    return true;

                idx = text.IndexOf(phrase, idx + 1, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool IsWordChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }

        #endregion

        #region Changed paths

        private static NodePathAnalysis AnalyzeChangedPaths(SVNRevisionNode node)
        {
            var result = new NodePathAnalysis
            {
                Info = BranchInfo.Unknown
            };

            if (node?.ChangedPaths == null || node.ChangedPaths.Count == 0)
                return result;

            var votes = new Dictionary<string, BranchVote>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < node.ChangedPaths.Count; i++)
            {
                string raw = node.ChangedPaths[i];
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                result.ChangedFilesCount++;

                var parsed = ParseChangedPath(raw);

                switch (parsed.Status)
                {
                    case 'A': result.AddedCount++; break;
                    case 'M': result.ModifiedCount++; break;
                    case 'D': result.DeletedCount++; break;
                    case 'R': result.ReplacedCount++; break;
                    case 'C': result.ConflictedCount++; break;
                    default: result.OtherCount++; break;
                }

                if (!parsed.HasLocation)
                {
                    if (result.FirstUnrecognizedPath == null)
                        result.FirstUnrecognizedPath = parsed.Path;
                    continue;
                }

                string key = ((int)parsed.Location.Type).ToString() + ":" + parsed.Location.Name;

                if (!votes.TryGetValue(key, out var vote))
                {
                    vote = new BranchVote
                    {
                        Name = parsed.Location.Name,
                        Type = parsed.Location.Type,
                        FirstIndex = i
                    };
                    votes[key] = vote;
                }

                vote.Count++;

                if (parsed.Location.IsRoot)
                {
                    vote.RootCount++;

                    if (parsed.Status == 'A' || parsed.Status == 'R')
                        vote.RootCreationCount++;

                    if (!string.IsNullOrEmpty(parsed.CopyFromPath) &&
                        string.IsNullOrEmpty(vote.RootCopyFromPath))
                    {
                        vote.RootCopyFromPath = parsed.CopyFromPath;
                        vote.RootCopyFromRev = parsed.CopyFromRev;
                    }
                }
            }

            BranchVote best = null;
            foreach (var vote in votes.Values)
            {
                if (best == null || IsBetterVote(vote, best))
                    best = vote;
            }

            if (best == null)
                return result;

            result.Info = best.Type == NodeType.Trunk
                ? BranchInfo.Trunk
                : new BranchInfo(best.Name, best.Type);

            result.HasRootPath = best.RootCreationCount > 0;
            result.RootCopyFromPath = best.RootCopyFromPath;
            result.RootCopyFromRev = best.RootCopyFromRev;

            return result;
        }

        private static bool IsBetterVote(BranchVote candidate, BranchVote current)
        {
            int candidateScore = candidate.Count + candidate.RootCreationCount * 1000 + candidate.RootCount * 10;
            int currentScore = current.Count + current.RootCreationCount * 1000 + current.RootCount * 10;

            if (candidateScore != currentScore)
                return candidateScore > currentScore;

            if (candidate.RootCreationCount != current.RootCreationCount)
                return candidate.RootCreationCount > current.RootCreationCount;

            if (candidate.RootCount != current.RootCount)
                return candidate.RootCount > current.RootCount;

            bool candidateIsTrunk = candidate.Type == NodeType.Trunk;
            bool currentIsTrunk = current.Type == NodeType.Trunk;
            if (candidateIsTrunk != currentIsTrunk)
                return !candidateIsTrunk;

            return candidate.FirstIndex < current.FirstIndex;
        }

        private static ParsedChangedPath ParseChangedPath(string raw)
        {
            var result = new ParsedChangedPath
            {
                Status = '?',
                Path = string.Empty,
                CopyFromPath = null,
                CopyFromRev = 0,
                HasLocation = false
            };

            if (string.IsNullOrWhiteSpace(raw))
                return result;

            string text = raw.Trim();

            if (text.Length >= 2 && IsStatusChar(text[0]) && text[1] == ' ')
            {
                result.Status = char.ToUpperInvariant(text[0]);
                text = text.Substring(2).TrimStart();
            }
            else if (text.Length >= 3 && IsStatusChar(text[0]) && text[1] == '+' && text[2] == ' ')
            {
                result.Status = char.ToUpperInvariant(text[0]);
                text = text.Substring(3).TrimStart();
            }

            int copyFromIndex = text.LastIndexOf(" (from ", StringComparison.OrdinalIgnoreCase);
            if (copyFromIndex > 0 && text.EndsWith(")", StringComparison.Ordinal))
            {
                int insideStart = copyFromIndex + 7;
                int insideLength = text.Length - insideStart - 1;

                if (insideLength > 0)
                {
                    string inside = text.Substring(insideStart, insideLength).Trim();
                    string copyFromPath = inside;
                    long copyFromRev = 0;
                    bool validCopyFrom = false;

                    int colon = inside.LastIndexOf(':');
                    if (colon > 0 && colon < inside.Length - 1)
                    {
                        string revText = inside.Substring(colon + 1).Trim();
                        if (long.TryParse(revText, out copyFromRev))
                        {
                            copyFromPath = inside.Substring(0, colon).Trim();
                            validCopyFrom = true;
                        }
                    }
                    else if (inside.StartsWith("/", StringComparison.Ordinal))
                    {
                        validCopyFrom = true;
                    }

                    if (validCopyFrom && !string.IsNullOrEmpty(copyFromPath))
                    {
                        result.CopyFromPath = copyFromPath.Replace('\\', '/');
                        result.CopyFromRev = copyFromRev;
                        text = text.Substring(0, copyFromIndex).Trim();
                    }
                }
            }

            result.Path = text.Replace('\\', '/').Trim();

            if (TryParseLocation(result.Path, out var location))
            {
                result.HasLocation = true;
                result.Location = location;
            }

            return result;
        }

        private static bool IsStatusChar(char c)
        {
            switch (char.ToUpperInvariant(c))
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

        private static bool TryParseLocation(string path, out PathLocation location)
        {
            location = default;

            if (string.IsNullOrWhiteSpace(path))
                return false;

            string normalized = path.Trim().Replace('\\', '/');
            string[] segments = normalized.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i].Trim();

                if (string.Equals(segment, "branches", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(segment, "tags", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= segments.Length)
                        return false;

                    string name = segments[i + 1].Trim();
                    if (string.IsNullOrEmpty(name))
                        return false;

                    location = new PathLocation
                    {
                        Name = name,
                        Type = string.Equals(segment, "branches", StringComparison.OrdinalIgnoreCase)
                            ? NodeType.Branch
                            : NodeType.Tag,
                        IsRoot = i + 2 == segments.Length
                    };
                    return true;
                }

                if (string.Equals(segment, TRUNK_NAME, StringComparison.OrdinalIgnoreCase))
                {
                    location = new PathLocation
                    {
                        Name = TRUNK_NAME,
                        Type = NodeType.Trunk,
                        IsRoot = i + 1 == segments.Length
                    };
                    return true;
                }
            }

            return false;
        }

        private static string ExtractBranch(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            var parsed = ParseChangedPath(path);
            return parsed.HasLocation ? parsed.Location.Name : null;
        }

        private static string DetectBranchParent(SVNRevisionNode node, string currentBranch)
        {
            if (node?.ChangedPaths == null)
                return null;

            for (int i = 0; i < node.ChangedPaths.Count; i++)
            {
                string raw = node.ChangedPaths[i];
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var parsed = ParseChangedPath(raw);
                if (string.IsNullOrEmpty(parsed.CopyFromPath))
                    continue;

                string parent = ExtractBranch(parsed.CopyFromPath);
                if (!string.IsNullOrEmpty(parent) &&
                    !string.Equals(parent, currentBranch, StringComparison.OrdinalIgnoreCase))
                {
                    return parent;
                }
            }

            return null;
        }

        #endregion

        #region Colors

        private static string StableBranchColor(string branchName)
        {
            uint hash = 2166136261u;

            if (!string.IsNullOrEmpty(branchName))
            {
                for (int i = 0; i < branchName.Length; i++)
                {
                    char c = char.ToLowerInvariant(branchName[i]);
                    hash ^= c;
                    hash *= 16777619u;
                }
            }

            float hue = (hash % 360u) / 360f;
            Color color = Color.HSVToRGB(hue, 0.72f, 1f);
            return "#" + ColorUtility.ToHtmlStringRGB(color);
        }

        #endregion
    }

    public class GraphData
    {
        public struct NodeInfo
        {
            public string BranchName;
            public NodeType Type;
            public string MergeSource;
            public string ParentBranch;
            public bool IsBranchPoint;
            public int ChangedFilesCount;

            public int AddedCount;
            public int ModifiedCount;
            public int DeletedCount;
            public int ReplacedCount;
            public int ConflictedCount;
            public int OtherCount;

            public bool HasMergeInfoChange;
            public string CopyFromPath;
            public long CopyFromRev;
        }

        public Dictionary<string, int> LaneMap = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, NodeType> BranchTypes = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> BranchFirstRev = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> BranchLastRev = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> BranchParent = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> BranchColors = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> MergedBranches = new(StringComparer.OrdinalIgnoreCase);
        public string[] ColumnToBranch;
        public int ColumnCount;
        public Dictionary<long, NodeInfo> NodeDetails = new();
    }
}