using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using SFB;

namespace SVN.Core
{
    public class SVNDiff : SVNBase, IDisposable
    {
        private const int DiffTimeoutSeconds = 120;
        private const int MaxPreviewLines = 2500;

        private static readonly Regex DiffSectionRegex = new Regex(@"@@ -(\d+),?\d* \+(\d+),?\d* @@", RegexOptions.Compiled);

        private CancellationTokenSource _operationCts;
        private int _disposed;
        private string _lastSnapshotDiffWorkingFilePath;
        private bool _isSnapshotDiffContext;

        public string LastSnapshotDiffWorkingFilePath => _lastSnapshotDiffWorkingFilePath;
        public bool IsSnapshotDiffContext => _isSnapshotDiffContext;

        public SVNDiff(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        protected override TMP_Text GetConsole() => svnUI?.DiffConsoleText ?? svnUI?.CommitConsoleContent;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _operationCts, null));
        }

        public void CancelOperation()
        {
            try { Volatile.Read(ref _operationCts)?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private bool TryEnterProcessing()
        {
            if (Volatile.Read(ref _disposed) == 1) return false;
            return TryStart();
        }

        private void ExitProcessing() => End();

        private void LogBoth(string msg)
        {
            SVNLogBridge.LogLine(msg);
            var console = svnUI?.DiffConsoleText ?? svnUI?.CommitConsoleContent;
            if (console != null)
                SVNLogBridge.UpdateUIField(console, msg, "DIFF", true);
        }

        private void PostLog(string msg) => PostToMainThread(() => LogBoth(msg));

        private void SafeFireAndForget(Func<Task> operation) => _ = FireAndForget(operation);

        private async Task FireAndForget(Func<Task> operation)
        {
            try { await operation().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { PostLog($"<color=#FFAA00>Unhandled:</color> {ex.Message}"); }
        }

        public void SetSnapshotDiffContext(string targetPath)
        {
            _lastSnapshotDiffWorkingFilePath = targetPath ?? string.Empty;
            _isSnapshotDiffContext = !string.IsNullOrWhiteSpace(_lastSnapshotDiffWorkingFilePath);

            if (_isSnapshotDiffContext)
                SetDiffTargetPath(_lastSnapshotDiffWorkingFilePath);

            PostToMainThread(() => DiffPanel.GetOrFind()?.SyncSnapshotButtonState());
        }

        private void ClearSnapshotDiffContext()
        {
            _isSnapshotDiffContext = false;
            PostToMainThread(() => DiffPanel.GetOrFind()?.SyncSnapshotButtonState());
        }

        public void ReturnToSnapshotsFromDiff()
        {
            string targetPath = _lastSnapshotDiffWorkingFilePath;

            if (string.IsNullOrWhiteSpace(targetPath))
                targetPath = svnManager?.WorkingDir;

            _isSnapshotDiffContext = false;

            PostToMainThread(() =>
            {
                var panelHandler = svnManager?.PanelHandler;
                panelHandler?.Button_OpenSnapshot();

                var snapshotPanel = FileSnapshotPanel.GetOrFind();
                if (snapshotPanel != null)
                {
                    snapshotPanel.gameObject.SetActive(true);
                    snapshotPanel.EnsureInitialized();
                }

                DiffPanel.GetOrFind()?.SyncSnapshotButtonState();

                if (string.IsNullOrWhiteSpace(targetPath))
                    SVNLogBridge.LogWarning("Snapshots: No recent snapshot file context available.");
            });
        }

        // === FIX (clear): czyści dedykowany panel diffa przed nowym runem.
        // Nie dotyka LogText (główny log) — tylko DiffConsoleText i
        // CommitConsoleContent, które są zarezerwowane na podgląd diffa.
        // Bez tego kolejny diff appendował się do poprzedniego raportu.
        private void ClearDiffPanel()
        {
            PostToMainThread(() =>
            {
                try
                {
                    if (svnUI?.DiffConsoleText != null)
                        svnUI.DiffConsoleText.text = string.Empty;

                    if (svnUI?.CommitConsoleContent != null)
                        svnUI.CommitConsoleContent.text = string.Empty;
                }
                catch { }
            });
        }

        public void ExecuteDiff()
        {
            ClearSnapshotDiffContext();
            string relativePath = svnUI?.DiffTargetFileInput?.text?.Trim();
            string uiDiffToolPath = svnUI?.SettingsDiffToolPathInput?.text;
            SafeFireAndForget(() => RunDiffAsync(relativePath, openExternal: true, uiDiffToolPath));
        }

        public Task ShowDiff(string relativePath, CancellationToken token = default)
        {
            ClearSnapshotDiffContext();
            if (!string.IsNullOrWhiteSpace(relativePath))
                SetDiffTargetPath(relativePath);

            string uiDiffToolPath = svnUI?.SettingsDiffToolPathInput?.text;
            return RunDiffAsync(relativePath, openExternal: true, uiDiffToolPath);
        }

        public Task ShowPreviewInUnity(string relativePath)
        {
            ClearSnapshotDiffContext();
            return RunDiffAsync(relativePath, openExternal: false, uiDiffToolPath: null);
        }

        public void OpenExternalDiff(SvnTreeElement element)
        {
            if (element == null) return;
            string pathSnapshot = element.FullPath;
            SafeFireAndForget(() => ShowDiff(pathSnapshot));
        }

        public void ExecuteDiffForElement(SvnTreeElement element)
        {
            if (element == null) return;
            string pathSnapshot = element.FullPath;
            SafeFireAndForget(() => ShowPreviewInUnity(pathSnapshot));
        }

        public void Button_BrowseDiffFilePath()
        {
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrEmpty(root))
            {
                PostLog("<color=#FFAA00>Error:</color> Working Directory is not set!");
                return;
            }

            var extensions = new[] { new ExtensionFilter("All Files", "*") };
            string[] paths = StandaloneFileBrowser.OpenFilePanel("Select File to Diff", root, extensions, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
                return;

            string selectedPath = paths[0].Replace('\\', '/');
            string normalizedRoot = root.Replace('\\', '/').TrimEnd('/');

            if (selectedPath.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
                selectedPath = selectedPath.Substring(normalizedRoot.Length + 1);
            else if (selectedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                selectedPath = "";
            else
                PostLog("<color=yellow>Warning:</color> Selected file is outside of the Working Directory!");

            PostToMainThread(() =>
            {
                if (svnUI?.DiffTargetFileInput != null)
                {
                    svnUI.DiffTargetFileInput.text = selectedPath;
                    LogBoth($"<color=green>Diff:</color> Selected file: {selectedPath}");
                }
            });
        }

        private async Task RunDiffAsync(string relativePath, bool openExternal, string uiDiffToolPath)
        {
            if (!TryEnterProcessing())
            {
                PostLog("<color=yellow>Diff already in progress – cancelling it. Try again in a moment.</color>");
                CancelOperation();
                return;
            }

            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DiffTimeoutSeconds));
            Interlocked.Exchange(ref _operationCts, cts);

            try
            {
                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    PostLog("<color=yellow>Please select or enter a file path first.</color>");
                    return;
                }

                if (string.IsNullOrWhiteSpace(svnManager?.WorkingDir))
                {
                    PostLog("<color=#FFAA00>Error:</color> Working Directory is not set!");
                    return;
                }

                if (!SVNShared.TryGetRelativePath(svnManager.WorkingDir, relativePath, out string safePath))
                {
                    PostLog("<color=#FFAA00>Error:</color> Invalid path or outside working directory.");
                    return;
                }

                if (string.IsNullOrWhiteSpace(safePath))
                {
                    PostLog("<color=yellow>No file selected.</color>");
                    return;
                }

                // === FIX (clear): panel czyszczony PO walidacji ścieżki, ale
                // PRZED komunikatem "Comparing:". Dzięki temu błędne wywołania
                // (pusta ścieżka, zła ścieżka) nie kasują poprzedniego raportu.
                ClearDiffPanel();

                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);
                await ShowDiffInternal(safePath, openExternal, cts.Token, uiDiffToolPath).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                PostLog("<color=#8B0000>Diff operation cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                PostLog($"<color=#FFAA00>Exception:</color> {ex.Message}");
            }
            finally
            {
                Interlocked.CompareExchange(ref _operationCts, null, cts);
                SVNShared.CancelAndDisposeLater(cts);
                ExitProcessing();
            }
        }

        private async Task ShowDiffInternal(
    string safePath,
    bool openExternal,
    CancellationToken token,
    string uiDiffToolPath)
        {
            string root = svnManager.WorkingDir;
            string fullPath = Path.Combine(root, safePath);

            if (Directory.Exists(fullPath))
            {
                PostLog("<color=yellow>Preview for directories is not supported. Select a file.</color>");
                return;
            }

            PostLog($"Comparing: <color=green>{safePath}</color>...");

            string diffContent;
            try
            {
                diffContent = await SvnRunner.RunAsync(
                    $"diff \"{SVNShared.EscapeSvnArg(safePath)}\"",
                    root, false, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                ReportDiffError(ex.Message, safePath, "BASE");
                return;
            }

            if (string.IsNullOrWhiteSpace(diffContent))
            {
                PostLog("<color=white>No local changes detected.</color>");
                return;
            }

            if (diffContent.Contains("Cannot display: file marked as a binary type"))
            {
                PostLog("<color=#8B0000>Binary File:</color> Opening Explorer...");
                string explorerPath = fullPath.Replace("/", "\\");
                PostToMainThread(() => SVNShared.TryStartProcess(
                    new ProcessStartInfo("explorer.exe", $"/select,\"{explorerPath}\"") { UseShellExecute = true },
                    ex => LogBoth($"<color=#FFAA00>Explorer failed ({ex.GetType().Name}):</color> {ex.Message}")));
                return;
            }

            string[] lines = SplitLines(diffContent);
            (int added, int removed) = CountDiffStats(lines);

            string diffCacheDir = GetDiffCacheDirectory();
            string uniqueId = Guid.NewGuid().ToString("N").Substring(0, 8);
            string tempDiffPath = Path.Combine(diffCacheDir, $"svn_diff_full_{uniqueId}.diff");
            string enrichedContent = FormatDiffForExternalEditor(diffContent, lines);
            await File.WriteAllTextAsync(tempDiffPath, enrichedContent, Encoding.UTF8, token).ConfigureAwait(false);
            SVNShared.CleanupOldFiles(diffCacheDir, "svn_diff_full_*.diff", TimeSpan.FromHours(72));

            bool openedExternal = false;
            if (openExternal)
            {
                string diffToolPath = ResolveDiffToolPath(uiDiffToolPath);
                if (diffToolPath.Length > 0 && File.Exists(diffToolPath))
                {
                    try
                    {
                        string fileName = Path.GetFileName(safePath);
                        string tempBasePath = Path.Combine(diffCacheDir, $"svn_base_{Guid.NewGuid():N}_{fileName}");
                        var (catExit, _) = await SvnRunner.RunToFileAsync(
                            $"cat -r BASE \"{SVNShared.EscapeSvnArg(safePath)}\"",
                            root, tempBasePath, token).ConfigureAwait(false);

                        if (catExit == 0)
                        {
                            string workingCopyPath = Path.GetFullPath(fullPath);
                            bool isTortoise = diffToolPath.IndexOf("TortoiseMerge", StringComparison.OrdinalIgnoreCase) >= 0;
                            string processArgs = isTortoise
                                ? $"/base:\"{tempBasePath}\" /mine:\"{workingCopyPath}\" /basename:\"{fileName} (BASE)\" /minename:\"{fileName} (Working)\""
                                : $"\"{tempBasePath}\" \"{workingCopyPath}\"";

                            var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            PostToMainThread(() =>
                            {
                                bool ok = SVNShared.TryStartProcess(
                                    new ProcessStartInfo(diffToolPath, processArgs) { UseShellExecute = true },
                                    ex => LogBoth($"<color=#FFAA00>Diff tool failed ({ex.GetType().Name}):</color> {ex.Message}"));
                                startedTcs.TrySetResult(ok);
                            });
                            openedExternal = await startedTcs.Task.ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        PostLog($"<color=#FFAA00>External tool error:</color> {ex.Message}");
                    }
                }

                if (!openedExternal)
                {
                    PostToMainThread(() =>
                    {
                        SVNShared.TryStartProcess(
                            new ProcessStartInfo(tempDiffPath) { UseShellExecute = true },
                            ex => LogBoth($"<color=#8B0000>Could not open .diff file:</color> {ex.Message}"));
                    });
                }
            }

            string formatted = FormatDiffForUnity(diffContent, lines);
            string summaryLog =
                $"<color=#00D0FF><b>Diff Summary:</b></color> " +
                $"<color=#6AFF9E>+{added}</color> / <color=#800020>-{removed}</color> " +
                $"| Full report: {tempDiffPath}";

            PostToMainThread(() => ApplyDiffTextToConsole(formatted, summaryLog));
        }

        private string ResolveDiffToolPath(string uiSnapshot)
        {
            string path = svnManager?.DiffToolPath;
            if (string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(uiSnapshot))
                path = uiSnapshot;
            if (string.IsNullOrWhiteSpace(path))
                path = SVNPrefs.GetString(SVNManager.KEY_DIFF_TOOL, "");

            path = path?.Trim().Trim('"');
            return path ?? "";
        }

        private string FormatDiffForUnity(string rawDiff, string[] lines)
        {
            var sb = new StringBuilder(Math.Max(512, rawDiff.Length));
            var propLines = new StringBuilder();
            int oldLine = 0, newLine = 0;
            bool hasSection = false;
            bool inPropertyBlock = false;
            int added = 0, removed = 0, unchanged = 0;
            int propAdded = 0, propRemoved = 0;
            string fileOld = "", fileNew = "";

            const string colNum = "#FFFFFF", colRem = "#800020", colAdd = "#6AFF9E",
                         colInfo = "#FFD800", colLegend = "#7A8A9E", colSep = "#4A5A6E";
            const int wNum = 8;
            const string monoStart = "<mspace=0.6em>", monoEnd = "</mspace>";
            const string sepText = "  │  ";

            string BuildPrefix(string oldText, string newText, string opText, string opColor)
            {
                return monoStart
                    + "<color=" + colNum + ">" + oldText.PadLeft(wNum) + "</color>"
                    + "<color=" + colSep + ">" + sepText + "</color>"
                    + "<color=" + colNum + ">" + newText.PadLeft(wNum) + "</color>"
                    + "<color=" + colSep + ">" + sepText + "</color>"
                    + "<color=" + opColor + ">" + opText.PadRight(3) + "</color>"
                    + "<color=" + colSep + ">" + sepText + "</color>"
                    + monoEnd;
            }

            string columnLegend = BuildPrefix("OLD", "NEW", "OP", colLegend)
                + $"<color={colLegend}>CONTENT</color>";

            foreach (string raw in lines)
            {
                if (!hasSection)
                {
                    if (raw.StartsWith("--- ")) { fileOld = raw.Substring(4).Trim(); continue; }
                    if (raw.StartsWith("+++ ")) { fileNew = raw.Substring(4).Trim(); continue; }
                    if (raw.StartsWith("Property changes on:"))
                    {
                        inPropertyBlock = true;
                        propLines.AppendLine($"<color={colInfo}>{EscapeForTMP(raw)}</color>");
                        continue;
                    }
                }

                if (raw.StartsWith("@@"))
                {
                    inPropertyBlock = false;
                    var match = DiffSectionRegex.Match(raw);
                    if (match.Success)
                    {
                        oldLine = int.Parse(match.Groups[1].Value);
                        newLine = int.Parse(match.Groups[2].Value);
                        hasSection = true;
                    }
                    sb.AppendLine($"\n<color={colInfo}>──────── SECTION (line {newLine}) ────────</color>");
                    continue;
                }

                if (inPropertyBlock)
                {
                    if (raw.StartsWith("Deleted: "))
                    {
                        propRemoved++;
                        propLines.AppendLine($"- <color={colRem}>{EscapeForTMP(raw)}</color>");
                    }
                    else if (raw.StartsWith("Added: "))
                    {
                        propAdded++;
                        propLines.AppendLine($"+ <color={colAdd}>{EscapeForTMP(raw)}</color>");
                    }
                    else if (raw.StartsWith("Modified: "))
                    {
                        propAdded++;
                        propRemoved++;
                        propLines.AppendLine($"~ <color={colInfo}>{EscapeForTMP(raw)}</color>");
                    }
                    else if (raw.StartsWith(@"\ No newline"))
                    {
                        propLines.AppendLine($"  <color={colLegend}>{EscapeForTMP(raw)}</color>");
                    }
                    else if (!string.IsNullOrWhiteSpace(raw) && !raw.StartsWith("___"))
                    {
                        propLines.AppendLine($"  <color={colLegend}>{EscapeForTMP(raw)}</color>");
                    }
                    continue;
                }

                if (raw.StartsWith("\\"))
                {
                    sb.Append(BuildPrefix("", "", "", colInfo))
                      .Append("<color=").Append(colInfo).Append(">\\ No newline at end of file</color>")
                      .AppendLine();
                    continue;
                }

                if (!hasSection) continue;

                string line = EscapeForTMP(raw.Replace("\t", "    "));

                if (raw.StartsWith("-"))
                {
                    removed++;
                    sb.Append(BuildPrefix(oldLine.ToString(), "", "-", colRem))
                      .Append("<color=").Append(colRem).Append('>')
                      .Append(line.Length > 1 ? line.Substring(1) : "")
                      .AppendLine("</color>");
                    oldLine++;
                }
                else if (raw.StartsWith("+"))
                {
                    added++;
                    sb.Append(BuildPrefix("", newLine.ToString(), "+", colAdd))
                      .Append("<color=").Append(colAdd).Append('>')
                      .Append(line.Length > 1 ? line.Substring(1) : "")
                      .AppendLine("</color>");
                    newLine++;
                }
                else
                {
                    unchanged++;
                    sb.Append(BuildPrefix(oldLine.ToString(), newLine.ToString(), "", colNum))
                      .AppendLine(line.Length > 1 ? line.Substring(1) : "");
                    oldLine++;
                    newLine++;
                }
            }

            var header = new StringBuilder(512);
            header.AppendLine("<color=#00D0FF><b>DIFF SUMMARY</b></color>")
                .AppendLine("<color=#DDDDDD>Original file:</color> " + EscapeForTMP(fileOld))
                .AppendLine("<color=#DDDDDD>Modified file:</color> " + EscapeForTMP(fileNew))
                .AppendLine()
                .AppendLine("<color=#6AFF9E>Added lines:</color> " + added)
                .AppendLine("<color=#800020>Removed lines:</color> " + removed)
                .AppendLine("<color=#FFFFFF>Unchanged lines:</color> " + unchanged)
                .AppendLine("<color=#FFD800>Property changes:</color> +" + propAdded + " / -" + propRemoved)
                .AppendLine("<color=#FFD800>Total changes:</color> " + (added + removed + propAdded + propRemoved))
                .AppendLine("\n────────────────────────────────────────")
                .AppendLine(columnLegend)
                .AppendLine("────────────────────────────────────────\n");

            string body = propLines.Length > 0
                ? propLines.ToString() + "\n" + sb.ToString()
                : sb.ToString();

            return header.ToString() + body;
        }

        public void SetDiffTargetPath(string path)
        {
            if (path == null) return;

            PostToMainThread(() =>
            {
                try
                {
                    var input = svnUI?.DiffTargetFileInput;
                    if (input != null)
                        input.text = path;
                }
                catch { }
            });
        }

        private string FormatDiffForExternalEditor(string rawDiff, string[] lines)
        {
            var sb = new StringBuilder(rawDiff.Length * 2);
            int oldLine = 0, newLine = 0;
            string indexFile = "Unknown", rev1 = "Original", rev2 = "Working copy";
            int added = 0, removed = 0;
            int propAdded = 0, propRemoved = 0;

            string ExtractVersion(string line)
            {
                int idx = line.LastIndexOf('(');
                return idx >= 0 ? line.Substring(idx).Trim() : line;
            }

            bool inHunk = false;
            bool inPropertyBlock = false;

            foreach (string raw in lines)
            {
                if (raw.Length == 0) continue;

                if (raw.StartsWith("Index: "))
                {
                    indexFile = raw.Substring(7).Trim();
                    inHunk = false;
                    inPropertyBlock = false;
                    continue;
                }

                if (raw.StartsWith("===")) continue;

                if (raw.StartsWith("Property changes on:"))
                {
                    inHunk = false;
                    inPropertyBlock = true;
                    if (indexFile == "Unknown")
                        indexFile = raw.Substring("Property changes on:".Length).Trim();
                    continue;
                }

                if (raw.StartsWith("@@") || raw.StartsWith("##"))
                {
                    inHunk = true;
                    inPropertyBlock = false;
                    continue;
                }

                if (raw.StartsWith(@"\ No newline")) continue;

                if (inPropertyBlock)
                {
                    if (raw.StartsWith("Deleted: ")) propRemoved++;
                    else if (raw.StartsWith("Added: ")) propAdded++;
                    else if (raw.StartsWith("Modified: ")) { propAdded++; propRemoved++; }
                    continue;
                }

                if (!inHunk)
                {
                    if (raw.StartsWith("--- ")) { rev1 = ExtractVersion(raw); continue; }
                    if (raw.StartsWith("+++ ")) { rev2 = ExtractVersion(raw); continue; }
                }

                char c = raw[0];
                if (c == '+') added++;
                else if (c == '-') removed++;
            }

            int boxWidth = 72;
            string hLine = new string('═', boxWidth);

            string PadCenter(string text, int width)
            {
                if (text.Length >= width) return text.Substring(0, width);
                int leftPad = (width - text.Length) / 2;
                return text.PadLeft(leftPad + text.Length).PadRight(width);
            }

            sb.AppendLine($"╔{hLine}╗");
            sb.AppendLine($"║{PadCenter("SVN FILE COMPARISON REPORT", boxWidth)}║");
            sb.AppendLine($"╠{hLine}╣");
            sb.AppendLine($"║ FILE : {Truncate(indexFile, boxWidth - 8).PadRight(boxWidth - 8)}║");
            sb.AppendLine($"║ BASE : {Truncate(rev1, boxWidth - 8).PadRight(boxWidth - 8)}║");
            sb.AppendLine($"║ MOD  : {Truncate(rev2, boxWidth - 8).PadRight(boxWidth - 8)}║");
            sb.AppendLine($"╠{hLine}╣");

            string statsText = propAdded > 0 || propRemoved > 0
                ? $"+{added} additions | -{removed} deletions | props +{propAdded}/-{propRemoved}"
                : $"+{added} additions | -{removed} deletions";
            sb.AppendLine($"║ STATS: {Truncate(statsText, boxWidth - 8).PadRight(boxWidth - 8)}║");
            sb.AppendLine($"╚{hLine}╝\n");

            string colSep = " │ ";
            string rowLine = new string('─', 7) + "─┼─" + new string('─', 7) + "─┼─" + new string('─', 5) + "─┼─" + new string('─', 60);
            string rowEdge = "┈" + rowLine + "┈";
            sb.AppendLine($"  {"OLD LINE",-7} {colSep} {"NEW LINE",-7} {colSep} {"OP",-3} {colSep} CODE CONTENT");
            sb.AppendLine(rowEdge);

            inHunk = false;
            inPropertyBlock = false;
            int propRow = 0;

            foreach (string raw in lines)
            {
                if (raw.Length == 0) continue;

                if (raw.StartsWith("Index:"))
                {
                    inHunk = false;
                    inPropertyBlock = false;
                    continue;
                }

                if (raw.StartsWith("===")) continue;

                if (raw.StartsWith("Property changes on:"))
                {
                    inHunk = false;
                    inPropertyBlock = true;
                    propRow = 0;
                    sb.AppendLine($"\n  ◄ PROPERTY CHANGES: {raw.Substring("Property changes on:".Length).Trim()} ►\n{rowEdge}");
                    continue;
                }

                if (raw.StartsWith("@@"))
                {
                    inHunk = true;
                    inPropertyBlock = false;
                    var match = DiffSectionRegex.Match(raw);
                    if (match.Success)
                    {
                        int.TryParse(match.Groups[1].Value, out oldLine);
                        int.TryParse(match.Groups[2].Value, out newLine);
                    }
                    sb.AppendLine($"\n  ◄ BLOCK START: Changes starting near line {newLine} ►\n{rowEdge}");
                    continue;
                }

                if (inPropertyBlock)
                {
                    if (raw.StartsWith("___")) continue;

                    if (raw.StartsWith(@"\ No newline"))
                    {
                        sb.AppendLine($"  {"",-7} {colSep} {"",-7} {colSep} {"",-3} {colSep} {raw}");
                        continue;
                    }

                    string op = " ";
                    string content = raw;
                    if (raw.StartsWith("Deleted: ")) op = "-";
                    else if (raw.StartsWith("Added: ")) op = "+";
                    else if (raw.StartsWith("Modified: ")) op = "~";
                    else if (raw.StartsWith("Added: ") || raw.StartsWith("##")) op = "+";
                    else if (raw.StartsWith("# -")) op = "-";

                    string pOld = propRow.ToString().PadLeft(7);
                    string pNew = op == "-" ? "".PadLeft(7) : propRow.ToString().PadLeft(7);
                    sb.AppendLine($"  {pOld} {colSep} {pNew} {colSep} {op,-3} {colSep} {content}");
                    propRow++;
                    continue;
                }

                if (raw.StartsWith(@"\ No newline"))
                {
                    sb.AppendLine($"  {"",-7} {colSep} {"",-7} {colSep} {"",-3} {colSep} {raw}");
                    continue;
                }

                if (!inHunk)
                {
                    if (raw.StartsWith("--- ")) continue;
                    if (raw.StartsWith("+++ ")) continue;
                }

                string sOld = oldLine.ToString().PadLeft(7);
                string sNew = newLine.ToString().PadLeft(7);

                if (raw.StartsWith("-"))
                {
                    sb.AppendLine($"  {sOld} {colSep} {"",-7} {colSep} {"-",3} {colSep} {raw.Substring(1)}");
                    oldLine++;
                }
                else if (raw.StartsWith("+"))
                {
                    sb.AppendLine($"  {"",-7} {colSep} {sNew} {colSep} {"+",3} {colSep} {raw.Substring(1)}");
                    newLine++;
                }
                else
                {
                    string content = raw.Length > 0 ? raw.Substring(1) : string.Empty;
                    sb.AppendLine($"  {sOld} {colSep} {sNew} {colSep} {"",-3} {colSep} {content}");
                    oldLine++;
                    newLine++;
                }
            }

            sb.AppendLine(rowEdge);
            return sb.ToString();
        }

        private static (int added, int removed) CountDiffStats(string[] lines)
        {
            int added = 0, removed = 0;
            bool inHunk = false;
            bool inPropertyBlock = false;

            foreach (string line in lines)
            {
                if (line.Length == 0) continue;

                if (line.StartsWith("Index:"))
                {
                    inHunk = false;
                    inPropertyBlock = false;
                    continue;
                }

                if (line.StartsWith("===")) continue;

                if (line.StartsWith("Property changes on:"))
                {
                    inHunk = false;
                    inPropertyBlock = true;
                    continue;
                }

                if (line.StartsWith("@@") || line.StartsWith("##"))
                {
                    inHunk = true;
                    inPropertyBlock = false;
                    continue;
                }

                if (inPropertyBlock) continue;
                if (line.StartsWith(@"\ No newline")) continue;
                if (!inHunk) continue;

                char c = line[0];
                if (c == '+') added++;
                else if (c == '-') removed++;
            }

            return (added, removed);
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            text = text.Trim();
            if (text.Length <= maxLen) return text;
            return text.Substring(0, maxLen - 3) + "...";
        }

        private static string[] SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return Array.Empty<string>();
            return text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        public Task ShowFileDiffAsync(string snapshotPath, string targetPath, string createdAtIso, bool openExternal = true)
        {
            string displayPath = !string.IsNullOrWhiteSpace(targetPath) ? targetPath : snapshotPath;
            if (!string.IsNullOrWhiteSpace(displayPath))
                SetDiffTargetPath(displayPath);

            return RunFileDiffAsync(snapshotPath, targetPath, createdAtIso, openExternal);
        }

        public Task ShowRevisionRangeDiffAsync(
    string relativePath,
    string fromRevision,
    string toRevision,
    bool openExternal = false)
        {
            if (!string.IsNullOrWhiteSpace(relativePath))
                SetDiffTargetPath(relativePath);

            string uiDiffToolPath = svnUI?.SettingsDiffToolPathInput?.text;
            return RunRevisionRangeDiffAsync(relativePath, fromRevision, toRevision, openExternal, uiDiffToolPath);
        }

        private async Task RunRevisionRangeDiffAsync(
    string relativePath,
    string fromRevision,
    string toRevision,
    bool openExternal,
    string uiDiffToolPath)
        {
            if (!TryEnterProcessing())
            {
                PostLog("<color=yellow>Diff already in progress – cancelling it. Try again in a moment.</color>");
                CancelOperation();
                return;
            }

            var cts = new CancellationTokenSource(TimeSpan.FromSeconds(DiffTimeoutSeconds));
            Interlocked.Exchange(ref _operationCts, cts);
            string revisionRange = BuildRevisionRange(fromRevision, toRevision);
            string safePath = relativePath ?? string.Empty;

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root))
                {
                    PostLog("<color=#FFAA00>Error:</color> Working Directory is not set!");
                    return;
                }

                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    PostLog("<color=yellow>Please select or enter a file path first.</color>");
                    return;
                }

                if (!SVNShared.TryGetRelativePath(root, relativePath, out safePath) || string.IsNullOrWhiteSpace(safePath))
                {
                    PostLog("<color=#FFAA00>Error:</color> Invalid path or outside working directory.");
                    return;
                }

                ClearDiffPanel();

                string diffContent;
                try
                {
                    diffContent = await SvnRunner.RunAsync(
                        $"diff -r {revisionRange} \"{SVNShared.EscapeSvnArg(safePath)}\"",
                        root, false, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    ReportDiffError(ex.Message, safePath, revisionRange);
                    return;
                }

                if (string.IsNullOrWhiteSpace(diffContent))
                {
                    PostLog($"<color=white>No changes in range {EscapeForTMP(revisionRange)} for '{EscapeForTMP(safePath)}'.</color>");
                    return;
                }

                string[] lines = SplitLines(diffContent);
                (int added, int removed) = CountDiffStats(lines);

                string diffCacheDir = GetDiffCacheDirectory();
                string uniqueId = Guid.NewGuid().ToString("N").Substring(0, 8);
                string tempDiffPath = Path.Combine(diffCacheDir, $"svn_diff_rev_{uniqueId}.diff");
                string enrichedContent = FormatDiffForExternalEditor(diffContent, lines);
                await File.WriteAllTextAsync(tempDiffPath, enrichedContent, Encoding.UTF8, cts.Token).ConfigureAwait(false);
                SVNShared.CleanupOldFiles(diffCacheDir, "svn_diff_rev_*.diff", TimeSpan.FromHours(72));

                if (openExternal)
                {
                    string diffToolPath = ResolveDiffToolPath(uiDiffToolPath);
                    string targetToOpen = diffToolPath.Length > 0 && File.Exists(diffToolPath) ? diffToolPath : tempDiffPath;
                    string args = targetToOpen == diffToolPath ? $"\"{tempDiffPath}\"" : string.Empty;

                    PostToMainThread(() => SVNShared.TryStartProcess(
                        new ProcessStartInfo(targetToOpen, args) { UseShellExecute = true },
                        ex => LogBoth($"<color=#FFAA00>Diff tool failed:</color> {ex.Message}")));
                }

                string formatted = FormatDiffForUnity(diffContent, lines);
                string summaryLog =
                    $"<color=#00D0FF><b>Diff Range ({EscapeForTMP(revisionRange)}):</b></color> " +
                    $"<color=#6AFF9E>+{added}</color> / <color=#800020>-{removed}</color> " +
                    $"| Full report: {tempDiffPath}";

                PostToMainThread(() => ApplyDiffTextToConsole(formatted, summaryLog));
            }
            catch (OperationCanceledException)
            {
                PostLog("<color=#8B0000>Diff operation cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                ReportDiffError(ex.Message, safePath, revisionRange);
            }
            finally
            {
                Interlocked.CompareExchange(ref _operationCts, null, cts);
                SVNShared.CancelAndDisposeLater(cts);
                ExitProcessing();
            }
        }

        private static string BuildRevisionRange(string fromRevision, string toRevision)
        {
            string from = (fromRevision ?? string.Empty).Trim();
            string to = (toRevision ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(from) && string.IsNullOrEmpty(to))
                return "PREV:COMMITTED";
            if (string.IsNullOrEmpty(from))
                return $"PREV:{to}";
            if (string.IsNullOrEmpty(to))
                return $"{from}:HEAD";
            return $"{from}:{to}";
        }

        private async Task<long?> TryGetPreviousFileRevisionAsync(
            string safePath,
            long targetRev,
            CancellationToken token)
        {
            string escaped = SVNShared.EscapeSvnArg(safePath);
            string logOut = await SvnRunner.RunAsync(
                $"log -l 2 -r {targetRev}:1 \"{escaped}\"@{targetRev}",
                svnManager.WorkingDir,
                false,
                token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(logOut))
                return null;

            var matches = Regex.Matches(logOut, @"(?m)^r(\d+)\s+\|");
            if (matches.Count >= 2 && long.TryParse(matches[1].Groups[1].Value, out long prev))
                return prev;

            return null;
        }

        private void OpenDiffPanelAfterSuccess()
        {
            var handler = svnManager?.PanelHandler ?? SVNManager.Instance?.PanelHandler;
            if (handler != null)
            {
                handler.Button_OpenDiff();
                return;
            }

            var diffPanel = DiffPanel.GetOrFind();
            if (diffPanel != null)
                diffPanel.gameObject.SetActive(true);
        }

        private async Task RunFileDiffAsync(
    string baseFilePath,
    string workingFilePath,
    string baseLabel,
    bool openExternal)
        {
            if (!string.IsNullOrWhiteSpace(workingFilePath))
                SetSnapshotDiffContext(workingFilePath);

            if (string.IsNullOrWhiteSpace(baseFilePath) || !File.Exists(baseFilePath))
            {
                PostLog("<color=#FFAA00>Diff error:</color> Snapshot file not found.");
                return;
            }

            if (string.IsNullOrWhiteSpace(workingFilePath) || !File.Exists(workingFilePath))
            {
                PostLog("<color=#FFAA00>Diff error:</color> Working file not found.");
                return;
            }

            if (IsLikelyBinaryFile(baseFilePath) || IsLikelyBinaryFile(workingFilePath))
            {
                PostLog("<color=#8B0000>Binary File:</color> Snapshot diff is only supported for text files.");
                return;
            }

            ClearDiffPanel();

            string fileName = Path.GetFileName(workingFilePath);
            string ext = Path.GetExtension(workingFilePath);
            string diffCacheDir = GetDiffCacheDirectory();
            string tempDir = Path.Combine(diffCacheDir, "SnapshotDiff");
            Directory.CreateDirectory(tempDir);

            string baseNameNoExt = Path.GetFileNameWithoutExtension(fileName);
            string tempBasePath = Path.Combine(tempDir, $"snap_{Guid.NewGuid():N}_{baseNameNoExt}{ext}");
            File.Copy(baseFilePath, tempBasePath, overwrite: true);

            string diffToolPath = ResolveDiffToolPath(svnUI?.SettingsDiffToolPathInput?.text);

            if (openExternal && diffToolPath.Length > 0 && File.Exists(diffToolPath))
            {
                string workingCopyPath = Path.GetFullPath(workingFilePath);
                bool isTortoise = diffToolPath.IndexOf("TortoiseMerge", StringComparison.OrdinalIgnoreCase) >= 0;

                string processArgs = isTortoise
                    ? $"/base:\"{tempBasePath}\" /mine:\"{workingCopyPath}\" " +
                      $"/basename:\"{fileName} ({baseLabel})\" /minename:\"{fileName} (Working)\""
                    : $"\"{tempBasePath}\" \"{workingCopyPath}\"";

                var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                PostToMainThread(() =>
                {
                    bool ok = SVNShared.TryStartProcess(new ProcessStartInfo
                    {
                        FileName = diffToolPath,
                        Arguments = processArgs,
                        UseShellExecute = true
                    },
                    ex => LogBoth($"<color=#FFAA00>Diff tool failed ({ex.GetType().Name}):</color> {ex.Message}"));

                    if (ok)
                        LogBoth($"<color=green>[Snapshot Diff] Opened in external tool:</color> {fileName}");

                    startedTcs.TrySetResult(ok);
                });

                bool started = await startedTcs.Task.ConfigureAwait(false);
                SVNShared.CleanupOldFiles(tempDir, "snap_*", TimeSpan.FromHours(72));

                if (started)
                {
                    PostToMainThread(OpenDiffPanelAfterSuccess);
                    return;
                }
            }

            string[] baseLines = await File.ReadAllLinesAsync(tempBasePath, Encoding.UTF8).ConfigureAwait(false);
            string[] workLines = await File.ReadAllLinesAsync(workingFilePath, Encoding.UTF8).ConfigureAwait(false);

            var sb = new StringBuilder(Math.Max(512, (baseLines.Length + workLines.Length) * 32));
            sb.AppendLine("<color=#00D0FF><b>SNAPSHOT DIFF PREVIEW</b></color>");
            sb.AppendLine($"<color=#DDDDDD>Snapshot ({EscapeForTMP(baseLabel)}):</color> {baseLines.Length} lines");
            sb.AppendLine($"<color=#DDDDDD>Working file:</color> {workLines.Length} lines");
            sb.AppendLine();

            int maxLines = Math.Max(baseLines.Length, workLines.Length);
            int previewLimit = Math.Min(maxLines, MaxPreviewLines);
            int added = 0, removed = 0;

            for (int i = 0; i < previewLimit; i++)
            {
                string b = i < baseLines.Length ? baseLines[i] : null;
                string w = i < workLines.Length ? workLines[i] : null;

                if (b == w)
                {
                    sb.AppendLine($"  {EscapeForTMP(w ?? string.Empty)}");
                }
                else
                {
                    if (b != null)
                    {
                        removed++;
                        sb.AppendLine($"<color=#800020>- {EscapeForTMP(b)}</color>");
                    }
                    if (w != null)
                    {
                        added++;
                        sb.AppendLine($"<color=#6AFF9E>+ {EscapeForTMP(w)}</color>");
                    }
                }
            }

            if (maxLines > previewLimit)
                sb.AppendLine($"\n<color=#FFD800>... truncated after {previewLimit} lines (total {maxLines}) ...</color>");

            string formatted = sb.ToString();
            string summaryLog =
                $"<color=#00D0FF><b>Snapshot Diff:</b></color> " +
                $"<color=#6AFF9E>+{added}</color> / <color=#800020>-{removed}</color> | {fileName}";

            PostToMainThread(() => ApplyDiffTextToConsole(formatted, summaryLog));
        }

        private static bool IsLikelyBinaryFile(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                int toRead = (int)Math.Min(fs.Length, 4096);
                byte[] buf = new byte[toRead];
                int read = fs.Read(buf, 0, toRead);
                for (int i = 0; i < read; i++)
                {
                    if (buf[i] == 0)
                        return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string FormatFriendlySvnError(string rawMessage, string filePath, string revisionHint = null)
        {
            string msg = rawMessage ?? string.Empty;

            if (msg.IndexOf("E160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("File not found:", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string revPart = string.IsNullOrWhiteSpace(revisionHint) ? "the requested revision" : $"revision {revisionHint}";
                string filePart = string.IsNullOrWhiteSpace(filePath) ? "this file" : $"'{filePath}'";
                return $"<color=#FFAA00>Revision mismatch:</color> {filePart} did not exist in {revPart} (check SVN Log for when it was added or moved).";
            }

            if (msg.IndexOf("E170000", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string filePart = string.IsNullOrWhiteSpace(filePath) ? "Path" : $"'{filePath}'";
                return $"<color=#FFAA00>Path not found:</color> {filePart} does not exist at this URL or revision.";
            }

            if (msg.IndexOf("E210002", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("Unable to connect", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("Network is unreachable", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "<color=#FF4444>Connection error:</color> Could not reach the SVN server. Check SSH/VPN and repository URL.";
            }

            if (msg.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("authorization failed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                msg.IndexOf("E170001", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "<color=#FF4444>Auth error:</color> SVN rejected credentials or SSH key.";
            }

            return $"<color=#FF4444>SVN Error:</color> {EscapeForTMP(msg)}";
        }

        private void ReportDiffError(string rawMessage, string filePath, string revisionHint = null)
        {
            string friendly = FormatFriendlySvnError(rawMessage, filePath, revisionHint);

            PostToMainThread(() =>
            {
                LogBoth(friendly);

                var console = svnUI?.DiffConsoleText ?? svnUI?.CommitConsoleContent;
                if (console != null)
                {
                    console.text = friendly;
                    console.ForceMeshUpdate(true, true);
                }
            });
        }

        private static string GetDiffCacheDirectory()
        {
            try
            {
                string baseDir = Application.persistentDataPath;
                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    string diffDir = Path.Combine(baseDir, "DiffCache");
                    Directory.CreateDirectory(diffDir);
                    return diffDir;
                }
            }
            catch
            {
                // Fallback poniżej
            }

            string tempFallback = Path.Combine(SVNPrefs.TemporaryCachePath, "DiffCache");
            Directory.CreateDirectory(tempFallback);
            return tempFallback;
        }

        private void ApplyDiffTextToConsole(string formatted, string summaryLogLine)
        {
            var targetField = svnUI?.DiffConsoleText ?? svnUI?.CommitConsoleContent ?? svnUI?.LogText;
            if (targetField != null)
            {
                targetField.textWrappingMode = TextWrappingModes.Normal;
                targetField.overflowMode = TextOverflowModes.Overflow;
                targetField.maxVisibleCharacters = int.MaxValue;
                targetField.text = formatted;
                targetField.ForceMeshUpdate(true, true);

                var scrollRect = targetField.GetComponentInParent<UnityEngine.UI.ScrollRect>();
                if (scrollRect != null && scrollRect.content != null)
                {
                    var fitter = scrollRect.content.GetComponent<UnityEngine.UI.ContentSizeFitter>();
                    if (fitter != null)
                        fitter.verticalFit = UnityEngine.UI.ContentSizeFitter.FitMode.PreferredSize;

                    Canvas.ForceUpdateCanvases();
                    UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(scrollRect.content);
                    scrollRect.verticalNormalizedPosition = 1f;
                }
            }

            if (!string.IsNullOrWhiteSpace(summaryLogLine))
                SVNLogBridge.LogLine(summaryLogLine);

            OpenDiffPanelAfterSuccess();
        }
    }
}