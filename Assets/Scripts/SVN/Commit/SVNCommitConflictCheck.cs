using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public sealed class SVNCommitConflictCheck
    {
        private readonly SVNManager _manager;
        private readonly SVNCommitUi _uiHelper;

        public SVNCommitConflictCheck(SVNManager manager, SVNCommitUi uiHelper)
        {
            _manager = manager;
            _uiHelper = uiHelper;
        }

        public async Task<bool> AbortIfConflictsPresentAsync(
            string operationName,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            string operation = NormalizeOperationName(operationName);
            string root = GetRoot();
            List<ConflictInfo> cachedConflicts = GetCachedConflicts(root);

            if (string.IsNullOrWhiteSpace(root))
            {
                if (cachedConflicts.Count > 0)
                {
                    LogBlocked(operation, cachedConflicts, "cached status");
                    OpenResolvePanel();
                    return true;
                }

                LogPreCheckWarning(
                    operation,
                    "working directory is not set");
                return false;
            }

            List<ConflictInfo> freshConflicts;

            try
            {
                freshConflicts = await GetFreshConflictsAsync(root, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (cachedConflicts.Count > 0)
                {
                    LogPreCheckWarning(
                        operation,
                        "fresh status failed, using cached conflicts: " +
                        TruncateEnd(SanitizeSingleLine(ex.Message), 300));

                    LogBlocked(operation, cachedConflicts, "cached status");
                    OpenResolvePanel();
                    return true;
                }

                // Nie blokujemy tutaj cleanupu. Jezeli WC jest locked,
                // Preparation ma szanse go naprawic, a Guard i sam
                // svn commit zweryfikuja konflikty jeszcze raz.
                LogPreCheckWarning(
                    operation,
                    TruncateEnd(SanitizeSingleLine(ex.Message), 300));
                return false;
            }

            token.ThrowIfCancellationRequested();

            if (freshConflicts.Count == 0)
                return false;

            LogBlocked(operation, freshConflicts, "fresh svn status");
            OpenResolvePanel();
            return true;
        }

        public bool AbortIfConflictsInSelection(
            List<SvnTreeElement> selectedItems,
            string operationName)
        {
            if (selectedItems == null || selectedItems.Count == 0)
                return false;

            string operation = NormalizeOperationName(operationName);
            string root = GetRoot();

            var byPath = new Dictionary<string, ConflictInfo>(
                StringComparer.OrdinalIgnoreCase);

            foreach (SvnTreeElement item in selectedItems)
            {
                if (item == null || !IsConflictStatus(item.Status))
                    continue;

                string rawPath = !string.IsNullOrWhiteSpace(item.FullPath)
                    ? item.FullPath
                    : item.Name;

                if (string.IsNullOrWhiteSpace(rawPath))
                    rawPath = "(unknown path)";

                string path = NormalizeConflictPath(root, ".", rawPath);
                AddConflict(byPath, path, ConflictKind.None);
            }

            if (byPath.Count == 0)
                return false;

            List<ConflictInfo> conflicts = SortedConflicts(byPath);

            LogBlocked(operation, conflicts, "selection");
            OpenResolvePanel();
            return true;
        }

        #region Fresh Status

        private async Task<List<ConflictInfo>> GetFreshConflictsAsync(
            string root,
            CancellationToken token)
        {
            string xml = await SvnRunner.RunAsync(
                    "status --xml",
                    root,
                    false,
                    token)
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(xml))
                throw new InvalidDataException("svn status --xml returned empty output.");

            return ParseStatusXml(root, xml, token);
        }

        private static List<ConflictInfo> ParseStatusXml(
            string root,
            string xml,
            CancellationToken token)
        {
            var byPath = new Dictionary<string, ConflictInfo>(
                StringComparer.OrdinalIgnoreCase);

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = true,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true
            };

            bool sawStatusElement = false;
            string targetPath = ".";
            string entryPath = null;

            using var stringReader = new StringReader(xml);
            using XmlReader reader = XmlReader.Create(stringReader, settings);

            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();

                if (reader.NodeType == XmlNodeType.Element)
                {
                    if (string.Equals(
                            reader.LocalName,
                            "status",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        sawStatusElement = true;
                        continue;
                    }

                    if (string.Equals(
                            reader.LocalName,
                            "target",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        targetPath = reader.GetAttribute("path") ?? ".";
                        entryPath = null;
                        continue;
                    }

                    if (string.Equals(
                            reader.LocalName,
                            "entry",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        entryPath = reader.GetAttribute("path");

                        if (reader.IsEmptyElement)
                            entryPath = null;

                        continue;
                    }

                    if (string.Equals(
                            reader.LocalName,
                            "wc-status",
                            StringComparison.OrdinalIgnoreCase) &&
                        entryPath != null)
                    {
                        string item = reader.GetAttribute("item") ?? string.Empty;
                        string props = reader.GetAttribute("props") ?? string.Empty;
                        string treeConflicted =
                            reader.GetAttribute("tree-conflicted") ?? string.Empty;

                        ConflictKind kind = ConflictKind.None;

                        if (string.Equals(
                                item,
                                "conflicted",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            kind |= ConflictKind.Text;
                        }

                        if (string.Equals(
                                props,
                                "conflicted",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            kind |= ConflictKind.Property;
                        }

                        if (string.Equals(
                                treeConflicted,
                                "true",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            kind |= ConflictKind.Tree;
                        }

                        if (kind != ConflictKind.None)
                        {
                            string rawPath = string.IsNullOrWhiteSpace(entryPath)
                                ? targetPath
                                : entryPath;

                            string path = NormalizeConflictPath(
                                root,
                                targetPath,
                                rawPath);

                            AddConflict(byPath, path, kind);
                        }

                        entryPath = null;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (string.Equals(
                            reader.LocalName,
                            "entry",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        entryPath = null;
                    }
                    else if (string.Equals(
                                 reader.LocalName,
                                 "target",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        targetPath = ".";
                        entryPath = null;
                    }
                }
            }

            if (!sawStatusElement)
                throw new InvalidDataException("svn status --xml output has no <status> element.");

            return SortedConflicts(byPath);
        }

        #endregion

        #region Cached Status

        private List<ConflictInfo> GetCachedConflicts(string root)
        {
            var byPath = new Dictionary<string, ConflictInfo>(
                StringComparer.OrdinalIgnoreCase);

            Dictionary<string, (string status, string size)> dict;

            try
            {
                dict = _manager?.CurrentStatusDict;
            }
            catch
            {
                return new List<ConflictInfo>();
            }

            if (dict == null || dict.Count == 0)
                return new List<ConflictInfo>();

            List<KeyValuePair<string, (string status, string size)>> snapshot = null;

            // CurrentStatusDict moze byc czyszczony przez refresh statusu
            // na innym watku. Jedna proba ponowienia wystarcza dla fallbacku.
            for (int attempt = 0; attempt < 2 && snapshot == null; attempt++)
            {
                try
                {
                    snapshot = new List<KeyValuePair<string, (string status, string size)>>(dict);
                }
                catch (InvalidOperationException)
                {
                    snapshot = null;
                }
                catch
                {
                    return new List<ConflictInfo>();
                }
            }

            if (snapshot == null)
                return new List<ConflictInfo>();

            foreach (var kv in snapshot)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;

                string status = kv.Value.status ?? string.Empty;

                if (!IsConflictStatus(status))
                    continue;

                string path = NormalizeConflictPath(root, ".", kv.Key);
                AddConflict(byPath, path, ConflictKind.None);
            }

            return SortedConflicts(byPath);
        }

        private static bool IsConflictStatus(string status)
        {
            if (string.IsNullOrWhiteSpace(status))
                return false;

            string value = status.Trim();

            if (string.Equals(value, "conflicted", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "conflict", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string compact = value.Replace(" ", string.Empty)
                                  .Replace("\t", string.Empty);

            // Tree/status dict trzyma zwykle samo "C", ale zdarzaja sie
            // zlozone statusy typu "MC" albo "C+" po stronie UI.
            return compact.Length <= 4 && compact.IndexOf('C') >= 0;
        }

        #endregion

        #region Logging / UI

        private void LogBlocked(
            string operation,
            List<ConflictInfo> conflicts,
            string source)
        {
            int count = conflicts?.Count ?? 0;
            string kindSummary = BuildKindSummary(conflicts);

            var sb = new StringBuilder(512);

            sb.AppendLine(
                $"<color={SVNColors.Error}><b>COMMIT BLOCKED - {count} UNRESOLVED CONFLICT(S)</b></color>");
            sb.AppendLine(
                $"<color={SVNColors.Warning}>SVN cannot commit items in conflict state (status 'C').</color>");
            sb.AppendLine(
                $"<color={SVNColors.Warning}>Resolve them first in the <b>Resolve</b> panel, then retry {EscapeRichText(operation)}.</color>");

            if (!string.IsNullOrWhiteSpace(kindSummary))
            {
                sb.AppendLine(
                    $"<color={SVNColors.StatusConflict}>Conflict kinds:</color> " +
                    $"<color={SVNColors.Info}>{EscapeRichText(kindSummary)}</color>");
            }

            sb.Append(
                $"<color={SVNColors.Dim}>Source: {EscapeRichText(source)}</color>");

            SafeLog(sb.ToString());

            try
            {
                SVNLogBridge.LogErrorToOutput(
                    $"[Commit] {operation} aborted: {count} unresolved conflict(s) " +
                    $"({source}): {BuildOutputConflictList(conflicts)}");
            }
            catch
            {
                // Output log nie moze wywrocic pre-checka.
            }
        }

        private void LogPreCheckWarning(string operation, string reason)
        {
            string safeReason = string.IsNullOrWhiteSpace(reason)
                ? "unknown error"
                : reason;

            SafeLog(
                $"<color={SVNColors.Warning}>Conflict pre-check failed for {EscapeRichText(operation)}: " +
                $"{EscapeRichText(safeReason)} - continuing, Guard/commit will verify again.</color>");

            try
            {
                SVNLogBridge.LogWarning(
                    $"[Commit] Conflict pre-check failed for {operation} ({safeReason}) - proceeding.");
            }
            catch
            {
                // Jak wyzej.
            }
        }

        private void SafeLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message) || _uiHelper == null)
                return;

            try
            {
                _uiHelper.Log(message);
            }
            catch
            {
                // UI moglo zostac zniszczone.
            }
        }

        private void OpenResolvePanel()
        {
            if (_uiHelper == null)
                return;

            try
            {
                _uiHelper.PostSafe(() =>
                {
                    try
                    {
                        _manager?.PanelHandler?.Button_OpenResolve();
                    }
                    catch
                    {
                        // Panel mogl zostac zniszczony.
                    }
                });
            }
            catch
            {
                // Jak wyzej.
            }
        }

        private static string BuildKindSummary(List<ConflictInfo> conflicts)
        {
            if (conflicts == null || conflicts.Count == 0)
                return string.Empty;

            int text = 0;
            int property = 0;
            int tree = 0;
            int unknown = 0;

            foreach (ConflictInfo conflict in conflicts)
            {
                if (conflict == null)
                    continue;

                if (conflict.Kind == ConflictKind.None)
                    unknown++;

                if ((conflict.Kind & ConflictKind.Text) != 0)
                    text++;

                if ((conflict.Kind & ConflictKind.Property) != 0)
                    property++;

                if ((conflict.Kind & ConflictKind.Tree) != 0)
                    tree++;
            }

            var parts = new List<string>(4);

            if (text > 0) parts.Add($"text:{text}");
            if (property > 0) parts.Add($"props:{property}");
            if (tree > 0) parts.Add($"tree:{tree}");
            if (unknown > 0) parts.Add($"C:{unknown}");

            return string.Join("  ", parts);
        }

        private static string BuildOutputConflictList(List<ConflictInfo> conflicts)
        {
            if (conflicts == null || conflicts.Count == 0)
                return string.Empty;

            const int maxListed = 50;
            var sb = new StringBuilder(1024);

            int listed = Math.Min(conflicts.Count, maxListed);

            for (int i = 0; i < listed; i++)
            {
                if (i > 0)
                    sb.Append("; ");

                ConflictInfo conflict = conflicts[i];

                sb.Append('[');
                sb.Append(KindLabel(conflict.Kind));
                sb.Append("] ");
                sb.Append(TruncateMiddle(conflict.Path, 260));
            }

            if (conflicts.Count > listed)
                sb.Append($"; ... and {conflicts.Count - listed} more");

            return TruncateEnd(sb.ToString(), 4000);
        }

        private static string KindLabel(ConflictKind kind)
        {
            if (kind == ConflictKind.None)
                return "C";

            var parts = new List<string>(3);

            if ((kind & ConflictKind.Text) != 0)
                parts.Add("text");

            if ((kind & ConflictKind.Property) != 0)
                parts.Add("props");

            if ((kind & ConflictKind.Tree) != 0)
                parts.Add("tree");

            return "C:" + string.Join("+", parts);
        }

        #endregion

        #region Paths / State

        private string GetRoot()
        {
            try
            {
                return NormalizeRootLocal(_manager?.WorkingDir);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void AddConflict(
            Dictionary<string, ConflictInfo> byPath,
            string path,
            ConflictKind kind)
        {
            if (byPath == null)
                return;

            string safePath = string.IsNullOrWhiteSpace(path)
                ? "."
                : path.Trim().Replace('\\', '/');

            if (byPath.TryGetValue(safePath, out ConflictInfo existing))
            {
                existing.Kind |= kind;
                return;
            }

            byPath[safePath] = new ConflictInfo
            {
                Path = safePath,
                Kind = kind
            };
        }

        private static List<ConflictInfo> SortedConflicts(
            Dictionary<string, ConflictInfo> byPath)
        {
            var result = new List<ConflictInfo>(byPath.Values);

            result.Sort((a, b) =>
                string.Compare(
                    a.Path,
                    b.Path,
                    StringComparison.OrdinalIgnoreCase));

            return result;
        }

        private static string NormalizeConflictPath(
            string root,
            string targetPath,
            string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                rawPath = targetPath;

            if (string.IsNullOrWhiteSpace(rawPath))
                return ".";

            string path = StripSurroundingQuotes(rawPath.Trim())
                .Replace('\\', '/')
                .Trim();

            string target = string.IsNullOrWhiteSpace(targetPath)
                ? "."
                : StripSurroundingQuotes(targetPath.Trim())
                    .Replace('\\', '/')
                    .Trim();

            if (string.Equals(path, ".svn-root", StringComparison.OrdinalIgnoreCase))
                return ".";

            if (path.StartsWith(".svn-root/", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(".svn-root/".Length);

            if (string.Equals(target, ".svn-root", StringComparison.OrdinalIgnoreCase))
                target = ".";

            if (target.StartsWith(".svn-root/", StringComparison.OrdinalIgnoreCase))
                target = target.Substring(".svn-root/".Length);

            if (Path.IsPathRooted(path))
            {
                string rootedPath = path;

                try
                {
                    rootedPath = Path.GetFullPath(
                            path.Replace('/', Path.DirectorySeparatorChar))
                        .Replace('\\', '/');
                }
                catch
                {
                    rootedPath = path;
                }

                if (string.IsNullOrWhiteSpace(root))
                    return rootedPath;

                string relative = MakeRelative(root, rootedPath);

                if (relative == null)
                    return rootedPath;

                path = string.IsNullOrWhiteSpace(relative)
                    ? "."
                    : relative;
            }
            else if (IsDriveRelativePath(path))
            {
                return path;
            }
            else if (!string.IsNullOrWhiteSpace(target) &&
                     target != "." &&
                     !string.Equals(path, target, StringComparison.OrdinalIgnoreCase) &&
                     !path.StartsWith(target + "/", StringComparison.OrdinalIgnoreCase))
            {
                if (Path.IsPathRooted(target))
                {
                    string rootedTarget = target;

                    try
                    {
                        rootedTarget = Path.GetFullPath(
                                target.Replace('/', Path.DirectorySeparatorChar))
                            .Replace('\\', '/');
                    }
                    catch
                    {
                        rootedTarget = target;
                    }

                    string relativeTarget = string.IsNullOrWhiteSpace(root)
                        ? null
                        : MakeRelative(root, rootedTarget);

                    target = relativeTarget ?? rootedTarget.TrimEnd('/');
                }

                path = target.TrimEnd('/') + "/" + path.TrimStart('/');
            }

            if (Path.IsPathRooted(path))
                return path;

            var segments = new List<string>();

            foreach (string segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                    continue;

                if (segment == "..")
                {
                    if (segments.Count == 0)
                        return path;

                    segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                segments.Add(segment);
            }

            if (segments.Count == 0)
                return ".";

            string canonical = string.Join("/", segments);

            return string.Equals(
                       canonical,
                       ".svn-root",
                       StringComparison.OrdinalIgnoreCase)
                ? "."
                : canonical;
        }

        private static string NormalizeRootLocal(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return string.Empty;

            string normalized = root.Trim().Replace('\\', '/');

            if (normalized.Length == 2 &&
                char.IsLetter(normalized[0]) &&
                normalized[1] == ':')
            {
                return string.Empty;
            }

            try
            {
                normalized = Path.GetFullPath(
                        normalized.Replace('/', Path.DirectorySeparatorChar))
                    .Replace('\\', '/');
            }
            catch
            {
                // Zostaw forme tekstowa.
            }

            if (normalized.Length > 3)
                normalized = normalized.TrimEnd('/');

            return normalized;
        }

        private static bool IsDriveRelativePath(string path)
        {
            return path.Length >= 2 &&
                   char.IsLetter(path[0]) &&
                   path[1] == ':' &&
                   (path.Length == 2 || path[2] != '/');
        }

        private static string StripSurroundingQuotes(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2)
                return value ?? string.Empty;

            char first = value[0];
            char last = value[value.Length - 1];

            if ((first == '"' && last == '"') ||
                (first == '\'' && last == '\''))
            {
                return value.Substring(1, value.Length - 2).Trim();
            }

            return value;
        }

        #endregion

        #region Text Helpers

        private static string NormalizeOperationName(string operationName)
        {
            string operation = SanitizeSingleLine(operationName);

            if (string.IsNullOrWhiteSpace(operation))
                operation = "Commit";

            return TruncateEnd(operation, 80);
        }

        private static string SanitizeSingleLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            var sb = new StringBuilder(text.Length);
            bool lastWasSpace = false;

            foreach (char c in text.Trim())
            {
                if (c == '\uFEFF' || c == '\0')
                    continue;

                if (char.IsControl(c) || char.IsWhiteSpace(c))
                {
                    if (!lastWasSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }

                    continue;
                }

                sb.Append(c);
                lastWasSpace = false;
            }

            return sb.ToString().Trim();
        }

        private static string EscapeRichText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
                return text;

            var sb = new StringBuilder(text.Length + 32);

            foreach (char c in text)
            {
                if (c == '<')
                    sb.Append("<noparse><</noparse>");
                else if (c == '>')
                    sb.Append("<noparse>></noparse>");
                else
                    sb.Append(c);
            }

            return sb.ToString();
        }

        private static string TruncateMiddle(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
                return text ?? string.Empty;

            if (maxLength <= 3)
                return text.Substring(0, maxLength);

            int tailLength = (maxLength - 3) * 2 / 3;
            int headLength = maxLength - 3 - tailLength;

            return text.Substring(0, headLength) +
                   "..." +
                   text.Substring(text.Length - tailLength);
        }

        private static string TruncateEnd(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
                return text ?? string.Empty;

            if (maxLength <= 3)
                return text.Substring(0, maxLength);

            return text.Substring(0, maxLength - 3) + "...";
        }

        [Flags]
        private enum ConflictKind
        {
            None = 0,
            Text = 1,
            Property = 2,
            Tree = 4
        }

        private sealed class ConflictInfo
        {
            public string Path;
            public ConflictKind Kind;
        }

        #endregion
    }
}