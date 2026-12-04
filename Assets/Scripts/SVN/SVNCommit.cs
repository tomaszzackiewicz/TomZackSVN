using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNCommit : SVNBase, IDisposable
    {
        private CancellationTokenSource _commitCTS;
        private int _processingFlag;
        private int _disposed;

        private int _commitFilesProcessed;
        private int _commitFilesTotal;

        private int _commitAddedCount;
        private int _commitDeletedCount;
        private int _commitUpdatedCount;
        private int _commitReplacedCount;

        private readonly List<long> _sendingFileSizes = new List<long>(256);
        private long _sendingTotalBytes;
        private readonly List<string> _sendingFilePaths = new List<string>(256);

        private string _lastSendingFilePath;
        private string _lastSendingLetter;
        private int _lastSendingCount;
        private int _lastSendingTotal;

        private int _transmittingDotsCount;
        private int _transmittingPhaseLogged;
        private readonly List<long> _sendingPrefixSums = new List<long>(256);
        private readonly List<char> _sendingLetters = new List<char>(256);
        private int _lastTransmittingDots;
        private long _lastTransmittingUiTick;
        private int _lastTransmittingProgressPct = -1;
        private string _commitRootNormalized;

        private long _lastCommitUiTick;
        private long _lastPreparationUiTick;
        private int _lastCommitProgressPercent = -1;
        private const int CommitUiThrottleMs = 50;

        // Pola uzywane przez ResetCommitCounters, wczesniej brakowalo ich deklaracji
        private bool _commitActive;
        private int _sendingPhaseLogged;
        private int _addingDeletingPhaseLogged;
        private int _sentCount;
        private int _addedDeletedCount;
        private int _lastAddedDeletingTotal;
        private int _committedRevision = -1;
        private bool _commitHadError;
        private string _commitLockOwner;
        private float _commitProgress;

        private const float ProgressSendingPhaseMax = 0.40f;
        private const float ProgressTransmittingPhase = 0.98f;
        private const float ProgressCommittingPhase = 0.99f;

        private const double BytesConversionFactor = 1024.0;
        private const int RefreshStatusTimeoutMs = 60000;

        private const string DisplayStatuses = "MADR?!C~";
        private const string PreProcessStatuses = "MADR?!";

        private static readonly Regex CommittedRevisionRegex = new(@"Committed revision\s+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SanitizeMessageRegex = new(@"[\uFEFF\u200B-\u200D\u202A-\u202E\u2060-\u2069\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.Compiled);

        public SVNCommit(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            UnityMainThreadDispatcher.EnsureExists();

            PostToMainThread(() =>
            {
                if (svnUI?.OperationProgressBar != null)
                    svnUI.OperationProgressBar.gameObject.SetActive(false);
            });
        }

        #region Processing Guard / Dispose

        private bool TryEnterProcessing()
        {
            if (Volatile.Read(ref _disposed) == 1) return false;

            if (Interlocked.Exchange(ref _processingFlag, 1) == 1)
            {
                LogToConsole($"<color={SVNColors.Error}>Another commit operation is already running.</color>");
                return false;
            }

            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _commitCTS, null));
        }

        #endregion

        #region Path Helpers

        private string MakeRelative(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return null;

            string cleanRoot = root.Replace('\\', '/').TrimEnd('/');
            string cleanPath = path.Replace('\\', '/').TrimEnd('/');

            if (string.Equals(cleanPath, cleanRoot, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string rootWithSlash = cleanRoot + "/";
            if (cleanPath.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase))
                return cleanPath.Substring(rootWithSlash.Length);

            return null;
        }

        private string FormatPathForSvn(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            return path.Replace('\\', '/').Trim();
        }

        private string ResolvePhysicalPath(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            string normalized = path.Replace('/', Path.DirectorySeparatorChar)
                                    .Replace('\\', Path.DirectorySeparatorChar)
                                    .Trim();

            if (normalized.StartsWith("." + Path.DirectorySeparatorChar))
                normalized = normalized.Substring(2);

            if (Path.IsPathRooted(normalized))
            {
                try { return Path.GetFullPath(normalized); }
                catch { return normalized; }
            }

            try
            {
                string rootNative = root.Replace('/', Path.DirectorySeparatorChar)
                                        .Replace('\\', Path.DirectorySeparatorChar);

                string combined = Path.Combine(rootNative, normalized);
                return Path.GetFullPath(combined);
            }
            catch
            {
                return null;
            }
        }

        #endregion

        #region General Helpers

        private static string SanitizeCommitMessage(string message)
        {
            if (string.IsNullOrEmpty(message)) return string.Empty;
            return SanitizeMessageRegex.Replace(message, string.Empty).Trim();
        }

        private string FormatCommitSize(long bytes)
        {
            if (bytes <= 0) return "0 B";

            string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
            double size = bytes;
            int order = 0;

            while (size >= BytesConversionFactor && order < suffixes.Length - 1)
            {
                order++;
                size /= BytesConversionFactor;
            }

            return $"{size:0.##} {suffixes[order]}";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 0) return "n/a";
            if (bytes == 0) return "0 B";

            string[] suffix = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double d = bytes;
            while (d >= 1024.0 && order < suffix.Length - 1)
            {
                order++;
                d /= 1024.0;
            }
            return $"{d:0.##} {suffix[order]}";
        }

        private static long CalculateDirectorySize(string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
                return 0;

            long size = 0;
            try
            {
                var dirInfo = new DirectoryInfo(folderPath);
                foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { size += file.Length; }
                    catch { }
                }
            }
            catch { }

            return size;
        }

        private List<string> GetUnresolvedConflicts()
        {
            var result = new List<string>();
            var dict = svnManager?.CurrentStatusDict;
            if (dict == null || dict.Count == 0) return result;

            foreach (var kv in dict)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                string status = kv.Value.status ?? "";
                if (status.IndexOf('C') >= 0)
                    result.Add(kv.Key);
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        private async Task<bool> AbortIfConflictsPresentAsync(string operationName)
        {
            var conflicts = GetUnresolvedConflicts();

            if (conflicts.Count == 0 &&
                (svnManager?.CurrentStatusDict == null || svnManager.CurrentStatusDict.Count == 0))
            {
                try
                {
                    string root = NormalizeRoot(svnManager.WorkingDir);
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        string raw = await SvnRunner.RunAsync("status", root).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            using var reader = new StringReader(raw);
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (line.Length < 8) continue;
                                char item = line[0];
                                char prop = line[1];
                                char tree = line.Length > 6 ? line[6] : ' ';
                                if (item == 'C' || prop == 'C' || tree == 'C')
                                    conflicts.Add(line.Substring(8).Trim());
                            }
                            conflicts.Sort(StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }
                catch (Exception ex)
                {
                    SVNLogBridge.LogWarning($"[Commit] Conflict pre-check failed ({ex.Message}) - proceeding.");
                    return false;
                }
            }

            if (conflicts.Count == 0) return false;

            var sb = new StringBuilder(conflicts.Count * 64 + 256);
            sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
            sb.AppendLine($"<color={SVNColors.Error}><b>  COMMIT BLOCKED - {conflicts.Count} UNRESOLVED CONFLICT(S)</b></color>");
            sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
            sb.AppendLine($"<color={SVNColors.Warning}>SVN cannot commit files in conflict state (status 'C').</color>");
            sb.AppendLine($"<color={SVNColors.Warning}>Resolve them first in the <b>Resolve</b> panel, then retry {operationName}.</color>");
            sb.AppendLine();
            sb.AppendLine($"<color={SVNColors.Dim}>Conflicted file(s):</color>");

            foreach (var p in conflicts.Take(20))
                sb.AppendLine($"  <color={SVNColors.StatusConflict}>[C]</color> {p}");
            if (conflicts.Count > 20)
                sb.AppendLine($"  <color={SVNColors.Dim}>... and {conflicts.Count - 20} more</color>");

            sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");

            LogToConsole(sb.ToString());
            SVNLogBridge.LogErrorToOutput($"[Commit] {operationName} aborted: {conflicts.Count} unresolved conflict(s).");

            PostToMainThread(() =>
            {
                try { svnManager?.PanelHandler?.Button_OpenResolve(); } catch { }
            });

            return true;
        }

        private bool AbortIfConflictsInSelection(List<SvnTreeElement> selectedItems, string operationName)
        {
            if (selectedItems == null) return false;
            var conflicts = selectedItems.Where(e => e != null && e.Status == "C").ToList();
            if (conflicts.Count == 0) return false;

            var sb = new StringBuilder(conflicts.Count * 64 + 256);
            sb.AppendLine($"<color={SVNColors.Error}><b>  COMMIT BLOCKED - {conflicts.Count} UNRESOLVED CONFLICT(S) IN SELECTION</b></color>");
            sb.AppendLine($"<color={SVNColors.Warning}>Resolve them first in the <b>Resolve</b> panel, then retry {operationName}.</color>");
            foreach (var p in conflicts.Take(20))
                sb.AppendLine($"  <color={SVNColors.StatusConflict}>[C]</color> {p.FullPath}");
            LogToConsole(sb.ToString());
            PostToMainThread(() =>
            {
                try { svnManager?.PanelHandler?.Button_OpenResolve(); } catch { }
            });
            return true;
        }

        private static List<SvnTreeElement> GetLeafSelection(List<SvnTreeElement> selected)
        {
            if (selected == null || selected.Count == 0)
                return new List<SvnTreeElement>();

            var normalized = new List<(SvnTreeElement El, string Norm)>(selected.Count);
            foreach (var e in selected)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.FullPath)) continue;
                string norm = NormalizeForCompare(e.FullPath);
                if (string.IsNullOrEmpty(norm)) continue;
                normalized.Add((e, norm));
            }

            if (normalized.Count == 0)
                return new List<SvnTreeElement>();

            normalized.Sort((a, b) => string.Compare(a.Norm, b.Norm, StringComparison.OrdinalIgnoreCase));

            var result = new List<SvnTreeElement>(normalized.Count);

            for (int i = 0; i < normalized.Count; i++)
            {
                var (el, norm) = normalized[i];

                if (string.Equals(norm, ".svn-root", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(el);
                    continue;
                }

                bool hasSelectedDescendant = false;
                string prefix = norm + "/";

                for (int j = i + 1; j < normalized.Count; j++)
                {
                    if (!normalized[j].Norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    hasSelectedDescendant = true;
                    break;
                }

                if (!hasSelectedDescendant)
                    result.Add(el);
            }

            return result;
        }

        private static string NormalizeForCompare(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return "";
            return fullPath.Replace('\\', '/').Trim().Trim('/');
        }

        #endregion

        #region Cancellation

        public void CancelOperation()
        {
            var cts = Volatile.Read(ref _commitCTS);
            if (cts == null || !IsProcessing) return;

            try
            {
                if (!cts.IsCancellationRequested)
                {
                    cts.Cancel();
                    LogToConsole($"<color={SVNColors.Error}><b>[System]</b> Cancellation requested - aborting commit...</color>");
                }
            }
            catch (ObjectDisposedException) { }
        }

        private void ClearCommitCts(CancellationTokenSource localCts)
        {
            if (Interlocked.CompareExchange(ref _commitCTS, null, localCts) == localCts)
            {
                _ = Task.Delay(1000).ContinueWith(_ => { try { localCts.Dispose(); } catch { } });
            }
        }

        #endregion

        #region Preview / List

        public async void ShowWhatWillBeCommitted()
        {
            if (!TryEnterProcessing()) return;
            try { await ShowWhatWillBeCommittedAsync(); }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] ShowWhatWillBeCommitted failed: {ex.Message}"); }
            finally { ExitProcessing(); }
        }

        private async Task ShowWhatWillBeCommittedAsync()
        {
            string root = NormalizeRoot(svnManager.WorkingDir);
            if (string.IsNullOrWhiteSpace(root)) return;

            var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root);
            var commitables = statusDict.Where(x => DisplayStatuses.Contains(x.Value.status ?? "")).ToList();

            const int MaxLinesToShow = 400;

            var sb = new StringBuilder(Math.Min(commitables.Count, MaxLinesToShow) * 48 + 256);
            sb.AppendLine("<b>Current working copy changes:</b>");

            int conflicts = commitables.Count(x => x.Value.status == "C");
            int obstructed = commitables.Count(x => x.Value.status == "~");

            if (conflicts > 0)
                sb.AppendLine($"<color={SVNColors.Error}><b>[!] {conflicts} UNRESOLVED CONFLICT(S) - resolve before committing!</b></color>");
            if (obstructed > 0)
                sb.AppendLine($"<color={SVNColors.StatusObstructed}><b>[!] {obstructed} OBSTRUCTED ITEM(S) (~) - fix before committing!</b></color>");
            if (conflicts > 0 || obstructed > 0)
                sb.AppendLine();

            var sorted = commitables
                .OrderBy(x => x.Value.status == "C" ? 0 : x.Value.status == "~" ? 1 : 2)
                .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Take(MaxLinesToShow)
                .ToList();

            foreach (var item in sorted)
            {
                string color = SVNColors.GetStatusHex(item.Value.status);

                if (item.Value.status == "C")
                    sb.AppendLine($"<color={color}><b>[C]</b></color> {item.Key}  <color={SVNColors.Error}><b>-&gt; RESOLVE FIRST</b></color>");
                else if (item.Value.status == "~")
                    sb.AppendLine($"<color={color}><b>[~]</b></color> {item.Key}  <color={SVNColors.StatusObstructed}><b>-&gt; FIX FIRST</b></color>");
                else
                    sb.AppendLine($"<color={color}>[{item.Value.status}]</color> {item.Key}");
            }

            if (commitables.Count > MaxLinesToShow)
            {
                sb.AppendLine();
                sb.AppendLine($"<color={SVNColors.Dim}>... and {commitables.Count - MaxLinesToShow} more items (list truncated for performance)</color>");
            }

            PostToMainThread(() => SVNLogBridge.UpdateUIField(svnUI.CommitConsoleContent, sb.ToString(), append: true));
        }

        public async void RefreshCommitList()
        {
            if (!TryEnterProcessing()) return;

            try
            {
                await RefreshCommitListAsync();
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Commit] RefreshCommitList failed: {ex.Message}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task RefreshCommitListAsync()
        {
            string root = NormalizeRoot(svnManager.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
            {
                RenderCommitList(null, 0);
                return;
            }

            bool expandUnversioned = true;
            var statusDict = await SVNStatus.GetChangesDictionaryAsync(root, expandUnversioned);

            var items = statusDict
                .Where(x => DisplayStatuses.Contains(x.Value.Status ?? ""))
                .Select(x => new SvnTreeElement
                {
                    FullPath = x.Key?.Replace('\\', '/'),
                    Status = x.Value.Status,
                    IsChecked = true
                })
                .Where(x => !string.IsNullOrWhiteSpace(x.FullPath))
                .ToList();

            long totalSize = await Task.Run(() =>
            {
                long size = 0;

                foreach (var item in items)
                {
                    if (item.Status == "!" || item.Status == "D")
                        continue;

                    try
                    {
                        string fullPhysicalPath = ResolvePhysicalPath(root, item.FullPath);
                        if (string.IsNullOrEmpty(fullPhysicalPath))
                            continue;

                        if (File.Exists(fullPhysicalPath))
                            size += new FileInfo(fullPhysicalPath).Length;
                    }
                    catch { }
                }

                return size;
            });

            RenderCommitList(items, totalSize);
        }

        public void RenderCommitList(List<SvnTreeElement> items, long totalSize)
        {
            string uiOutput;
            const int MaxLinesToShow = 400;

            if (items == null || items.Count == 0)
            {
                uiOutput = "No changes to commit.";
            }
            else
            {
                var sb = new StringBuilder(Math.Min(items.Count, MaxLinesToShow) * 48 + 256);

                int conflicts = items.Count(i => i.Status == "C");
                int obstructed = items.Count(i => i.Status == "~");

                if (conflicts > 0)
                {
                    sb.AppendLine($"<color={SVNColors.Error}><b>[!] {conflicts} UNRESOLVED CONFLICT(S) - resolve before committing!</b></color>");
                    sb.AppendLine($"<color={SVNColors.Dim}><i>These will be skipped by Commit Selected. Use Resolve panel first.</i></color>");
                    sb.AppendLine();
                }
                if (obstructed > 0)
                {
                    sb.AppendLine($"<color={SVNColors.StatusObstructed}><b>[!] {obstructed} OBSTRUCTED ITEM(S) (~) - fix before committing!</b></color>");
                    sb.AppendLine();
                }

                sb.AppendLine($"<b>Files to be committed</b> (Payload: <color={SVNColors.Header}>{FormatCommitSize(totalSize)}</color>):");

                var sorted = items
                    .OrderBy(i => i.Status == "C" ? 0 : i.Status == "~" ? 1 : 2)
                    .ThenBy(i => i.FullPath, StringComparer.OrdinalIgnoreCase)
                    .Take(MaxLinesToShow);

                foreach (var item in sorted)
                {
                    string color = SVNColors.GetStatusHex(item.Status);

                    if (item.Status == "C")
                        sb.AppendLine($"<color={color}><b>[C]</b></color> {item.FullPath}  <color={SVNColors.Error}><b>-&gt; RESOLVE FIRST</b></color>");
                    else if (item.Status == "~")
                        sb.AppendLine($"<color={color}><b>[~]</b></color> {item.FullPath}  <color={SVNColors.StatusObstructed}><b>-&gt; FIX FIRST</b></color>");
                    else
                        sb.AppendLine($"<color={color}>[{item.Status}]</color> {item.FullPath}");
                }

                if (items.Count > MaxLinesToShow)
                {
                    sb.AppendLine();
                    sb.AppendLine($"<color={SVNColors.Dim}>... and {items.Count - MaxLinesToShow} more items (list truncated for performance)</color>");
                }

                uiOutput = sb.ToString();
            }

            PostToMainThread(() => SVNLogBridge.UpdateUIField(svnUI.CommitConsoleContent, uiOutput, append: false));
        }

        #endregion

        #region Revert Missing

        public async void ExecuteRevertAllMissing()
        {
            if (!TryEnterProcessing()) return;

            try
            {
                await RevertAllMissingAsync();
                LogToConsole($"<color={SVNColors.Success}><b>[System]</b> Repair process finished.</color>");
            }
            catch (Exception ex)
            {
                LogToConsole($"<color={SVNColors.Warning}>Revert Error:</color> {ex.Message}");
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task RevertAllMissingAsync()
        {
            string root = NormalizeRoot(svnManager.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
            {
                LogToConsole($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                return;
            }

            LogToConsole("<b>[Revert]</b> Starting recovery of missing files...");

            string rawStatus = await SvnRunner.RunAsync("status", root);
            var filesToRevert = new List<string>();

            using (var reader = new StringReader(rawStatus))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string path = svnManager.ExtractPathFromStatusLine(line, "!");
                    if (string.IsNullOrWhiteSpace(path)) continue;

                    string relative = Path.IsPathRooted(path) ? MakeRelative(root, path) : path;
                    relative = FormatPathForSvn(relative);

                    if (!string.IsNullOrWhiteSpace(relative))
                        filesToRevert.Add(relative);
                }
            }

            if (filesToRevert.Count == 0)
            {
                LogToConsole($"<color={SVNColors.Success}>No missing files found.</color>");
                return;
            }

            LogToConsole($"Found {filesToRevert.Count} missing files. Restoring...");

            const int batchSize = 20;
            for (int i = 0; i < filesToRevert.Count; i += batchSize)
            {
                var batch = filesToRevert.Skip(i).Take(batchSize)
                    .Select(p => $"\"{p.Replace("\"", "\\\"")}\"");

                string command = "revert --depth infinity " + string.Join(" ", batch);
                await SvnRunner.RunAsync(command, root);
            }

            var statusModule = svnManager.GetModule<SVNStatus>();
            statusModule?.ClearTreeAndCache();

            PostToMainThread(() =>
            {
                if (svnUI.TreeDisplay != null)
                    SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "", "TREE", append: false);
                if (svnUI.CommitTreeDisplay != null)
                    SVNLogBridge.UpdateUIField(svnUI.CommitTreeDisplay, "", "COMMIT_TREE", append: false);
            });

            if (statusModule != null)
                await statusModule.ExecuteRefreshWithAutoExpand();

            LogToConsole($"<color={SVNColors.Success}><b>SUCCESS!</b> Missing files restored.</color>");
        }

        #endregion

        #region Commit Entry Points

        public async void CommitSelected()
        {
            string rawMessage = svnUI.CommitMessageInput?.text;
            string message = SanitizeCommitMessage(rawMessage);

            if (string.IsNullOrWhiteSpace(message))
            {
                LogToConsole($"<color={SVNColors.Warning}>Error:</color> Please enter a commit message!");
                return;
            }

            List<SvnTreeElement> snapshot = null;
            try
            {
                var current = svnManager.GetModule<SVNStatus>()?.GetCurrentData();
                if (current != null)
                {
                    snapshot = current
                        .Where(e => e != null && e.IsChecked && !string.IsNullOrWhiteSpace(e.FullPath))
                        .Select(e => new SvnTreeElement
                        {
                            FullPath = e.FullPath,
                            Name = e.Name,
                            Status = e.Status,
                            IsChecked = true,
                            IsFolder = e.IsFolder,
                            Depth = e.Depth,
                            IsExpanded = e.IsExpanded
                        })
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Commit] Snapshot failed: {ex.Message}");
                LogToConsole($"<color={SVNColors.Error}>Error:</color> Could not read current selection. Refresh the tree and try again.");
                return;
            }

            if (snapshot == null)
            {
                LogToConsole($"<color={SVNColors.Error}>Error:</color> No tree data available. Refresh and try again.");
                return;
            }

            if (snapshot.Count == 0)
            {
                LogToConsole($"<color={SVNColors.Error}>Nothing selected for commit.</color>");
                return;
            }

            if (AbortIfConflictsInSelection(snapshot, "Commit Selected"))
                return;

            try { await ExecuteCommitSelected(message, snapshot); }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] CommitSelected failed: {ex.Message}"); }
        }

        public async void CommitAll()
        {
            try { await CommitAllAsync(); }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] CommitAll failed: {ex.Message}"); }
        }

        #endregion

        #region Commit All

        private async Task CommitAllAsync()
        {
            if (!TryEnterProcessing()) return;

            try
            {
                string rawMessage = svnUI.CommitMessageInput?.text;
                string message = SanitizeCommitMessage(rawMessage);

                if (string.IsNullOrWhiteSpace(message))
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> Commit message is empty!");
                    return;
                }

                string root = NormalizeRoot(svnManager.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                    return;
                }

                if (await AbortIfConflictsPresentAsync("Commit All").ConfigureAwait(false))
                    return;

                await svnManagerCancelBackgroundSafe();

                var localCts = new CancellationTokenSource();
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _commitCTS, localCts));

                CancellationToken token = localCts.Token;
                string msgFile = Path.Combine(Path.GetTempPath(), $"svn_msg_{Guid.NewGuid():N}.txt");

                ClearCommitConsole();
                ResetCommitCounters();
                _commitRootNormalized = root;
                SetCommitCurrentFileText($"<color={SVNColors.Header}><b>Preparing Commit All...</b></color>");

                try
                {
                    await Task.Run(() => File.WriteAllText(msgFile, message, new UTF8Encoding(false)), token);

                    LogToConsole("<b>Initiating Commit All...</b>");

                    bool cleanupOk = await CleanupWorkingCopy(root, token, "<b>[1/4]</b> Cleaning up working copy...");
                    if (!cleanupOk) return;

                    LogToConsole("<b>[2/4]</b> Scheduling missing files for deletion...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[2/4]</b> Scheduling missing files for deletion...</color>");
                    var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root);
                    var missingRelPaths = statusDict
                        .Where(x => x.Value.status == "!")
                        .Select(x => MakeRelative(root, x.Key) ?? x.Key)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(NormalizeRelativeTarget)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .ToList();

                    await ScheduleMissingForDeletion(root, missingRelPaths, token);

                    LogToConsole("<b>[3/4]</b> Checking for new/unversioned files...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[3/4]</b> Checking for new/unversioned files...</color>");

                    var currentStatus = await SvnRunner.GetFullStatusDictionaryAsync(root);
                    var unversionedPaths = currentStatus
                        .Where(x => x.Value.status == "?")
                        .Select(x => MakeRelative(root, x.Key) ?? x.Key)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(NormalizeRelativeTarget)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .ToList();

                    var ignoreModule = svnManager?.GetModule<SVNIgnore>();
                    if (unversionedPaths.Count > 0 && ignoreModule != null)
                    {
                        int before = unversionedPaths.Count;
                        unversionedPaths = unversionedPaths.Where(p =>
                        {
                            try { return !ignoreModule.IsPathIgnoredLocally(p); }
                            catch { return true; }
                        }).ToList();
                        int skipped = before - unversionedPaths.Count;
                        if (skipped > 0)
                            LogToConsole($"<color={SVNColors.Dim}>Skipped {skipped} ignored unversioned item(s).</color>");
                    }

                    if (unversionedPaths.Count > 0)
                    {
                        LogToConsole($"Found {unversionedPaths.Count} new file(s). Adding to SVN...");
                        SetCommitCurrentFileText($"<color={SVNColors.Info}>Adding {unversionedPaths.Count} new item(s) to SVN...</color>");
                        string addTargetsFile = Path.Combine(Path.GetTempPath(), $"svn_add_{Guid.NewGuid():N}.txt");
                        try
                        {
                            await Task.Run(() => File.WriteAllLines(addTargetsFile, unversionedPaths, new UTF8Encoding(false)), token);
                            await RunPreparationCommandLiveAsync(
    $"add --parents --targets \"{addTargetsFile}\"",
    root,
    token,
    "[3/4] Adding to SVN");
                            LogToConsole($"<color={SVNColors.Success}>Indexing complete.</color>");
                            SetCommitCurrentFileText($"<color={SVNColors.Success}>Indexing complete.</color>");
                        }
                        finally
                        {
                            TryDeleteFile(addTargetsFile);
                        }
                    }
                    else
                    {
                        LogToConsole($"<color={SVNColors.Success}>No new files to add.</color>");
                    }

                    LogToConsole("<b>[4/4]</b> Sending to server...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[4/4]</b> Sending to server...</color>");
                    Interlocked.Exchange(ref _commitFilesProcessed, 0);
                    Interlocked.Exchange(ref _commitFilesTotal, 0);

                    ShowProgressBar(0.02f);

                    string command = $"commit --no-unlock -F \"{msgFile}\" --non-interactive .";

                    try
                    {
                        await RunCommitProcessAsync(command, root, token);
                        UpdateProgress(1.0f);

                        SVNStatus.ClearLockCache();
                        svnManager.DiskChangesDetected = true;

                        PostToMainThread(() =>
                        {
                            if (svnUI.CommitMessageInput != null)
                                svnUI.CommitMessageInput.text = "";
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        LogToConsole($"<color={SVNColors.Error}><b>[ABORTED]</b> Commit cancelled.</color>");
                        RunPostCancelCleanup(root);
                    }
                    catch (Exception ex)
                    {
                        if (ex.Message.Contains("E160037"))
                        {
                            LogToConsole($"<color={SVNColors.Error}><b>[LOCK ERROR]</b> E160037 - a file locked by another user blocks the commit.</color>");
                            LogToConsole($"<color={SVNColors.Warning}>Open the Lock panel, check the locked file, release or steal the lock, then retry.</color>");
                        }
                        else if (ex.Message.Contains("E155015"))
                        {
                            LogToConsole($"<color={SVNColors.Warning}><b>[BLOCKED]</b> Commit failed - unresolved conflict(s) remain.</color>");
                            LogToConsole($"<color={SVNColors.Warning}>Use the Resolve panel or Terminal (svn resolve) to fix them, then retry.</color>");
                        }
                        else
                        {
                            LogToConsole($"<color={SVNColors.Warning}>Error:</color> {ex.Message}");
                        }
                    }
                }
                finally
                {
                    ClearCommitCts(localCts);
                    HideProgressBar();
                    TryDeleteFile(msgFile);
                    await SafeRefreshStatusAsync();
                }
            }
            finally
            {
                ExitProcessing();
            }
        }

        private async Task svnManagerCancelBackgroundSafe()
        {
            await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);
        }

        #endregion

        #region Commit Selected

        private List<string> InjectMissingParentPaths(HashSet<string> selectedPaths, List<SvnTreeElement> allElements)
        {
            var result = new List<string>(selectedPaths);
            var resultSet = new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
            var elementDict = new Dictionary<string, SvnTreeElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in allElements)
            {
                if (e == null || string.IsNullOrEmpty(e.FullPath)) continue;
                elementDict.TryAdd(NormalizeForCompare(e.FullPath), e);
            }

            foreach (var path in selectedPaths)
            {
                if (string.IsNullOrEmpty(path) || !path.Contains("/")) continue;

                var parts = path.Split('/');
                string currentParent = "";

                for (int i = 0; i < parts.Length - 1; i++)
                {
                    currentParent = string.IsNullOrEmpty(currentParent) ? parts[i] : currentParent + "/" + parts[i];

                    if (!resultSet.Contains(currentParent))
                    {
                        if (elementDict.TryGetValue(NormalizeForCompare(currentParent), out var parentEl))
                        {
                            if (parentEl.Status == "?" || parentEl.Status == "!" || parentEl.Status == "A")
                            {
                                result.Add(currentParent);
                                resultSet.Add(currentParent);
                            }
                        }
                    }
                }
            }

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task ExecuteCommitSelected(string message)
        {
            List<SvnTreeElement> snapshot = null;
            try
            {
                var current = svnManager.GetModule<SVNStatus>()?.GetCurrentData();
                if (current != null)
                {
                    snapshot = current
                        .Where(e => e != null && e.IsChecked && !string.IsNullOrWhiteSpace(e.FullPath))
                        .Select(e => new SvnTreeElement
                        {
                            FullPath = e.FullPath,
                            Name = e.Name,
                            Status = e.Status,
                            IsChecked = true,
                            IsFolder = e.IsFolder,
                            Depth = e.Depth,
                            IsExpanded = e.IsExpanded
                        })
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Commit] Snapshot (no-arg overload) failed: {ex.Message}");
            }

            if (snapshot == null || snapshot.Count == 0)
            {
                LogToConsole($"<color={SVNColors.Error}>Nothing selected for commit.</color>");
                return;
            }

            await ExecuteCommitSelected(message, snapshot);
        }

        public async Task ExecuteCommitSelected(string message, List<SvnTreeElement> selectionSnapshot)
        {
            message = SanitizeCommitMessage(message);
            if (string.IsNullOrWhiteSpace(message))
            {
                LogToConsole($"<color={SVNColors.Warning}>Error:</color> Commit message is empty!");
                return;
            }

            if (!TryEnterProcessing()) return;

            try
            {
                string root = NormalizeRoot(svnManager.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                    return;
                }

                var statusModule = svnManager.GetModule<SVNStatus>();
                if (statusModule == null)
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> SVN Status module not found.");
                    return;
                }

                var allElements = statusModule.GetCurrentData()?.ToList() ?? new List<SvnTreeElement>();

                await svnManagerCancelBackgroundSafe();

                var selectedItems = (selectionSnapshot != null && selectionSnapshot.Count > 0)
                    ? selectionSnapshot.Where(e => e != null).ToList()
                    : allElements.Where(e => e != null && e.IsChecked).ToList();

                if (allElements.Count == 0 && selectedItems.Count == 0)
                {
                    LogToConsole($"<color={SVNColors.Warning}>No SVN changes detected.</color>");
                    return;
                }

                if (selectedItems.Count == 0)
                {
                    LogToConsole($"<color={SVNColors.Error}>Nothing selected for commit.</color>");
                    return;
                }

                if (AbortIfConflictsInSelection(selectedItems, "Commit Selected"))
                    return;

                if (await AbortIfConflictsPresentAsync("Commit Selected").ConfigureAwait(false))
                    return;

                selectedItems = selectedItems.Where(e => PreProcessStatuses.Contains(e.Status ?? "")).ToList();
                if (selectedItems.Count == 0)
                {
                    LogToConsole($"<color={SVNColors.Warning}>No valid files to commit.</color>");
                    return;
                }

                LogToConsole($"<color={SVNColors.Dim}>Selected: {selectedItems.Count} item(s)</color>");

                selectedItems = GetLeafSelection(selectedItems);
                LogToConsole($"<color={SVNColors.Dim}>Selected leaves: {selectedItems.Count} item(s)</color>");

                if (selectedItems.Count == 0)
                {
                    LogToConsole($"<color={SVNColors.Warning}>No leaf targets left after filtering.</color>");
                    return;
                }

                var localCts = new CancellationTokenSource();
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _commitCTS, localCts));

                CancellationToken token = localCts.Token;
                string msgFile = Path.Combine(Path.GetTempPath(), $"svn_msg_{Guid.NewGuid():N}.txt");

                ClearCommitConsole();
                ResetCommitCounters();
                _commitRootNormalized = root;
                SetCommitCurrentFileText($"<color={SVNColors.Header}><b>Preparing Commit Selected...</b></color>");

                try
                {
                    await Task.Run(() => File.WriteAllText(msgFile, message, new UTF8Encoding(false)), token);

                    LogToConsole("<b>Initiating Commit Selected...</b>");

                    bool cleanupOk = await CleanupWorkingCopy(root, token, "<b>[1/4]</b> Cleaning up working copy...");
                    if (!cleanupOk) return;

                    var missingRelPaths = selectedItems
                        .Where(e => e.Status == "!")
                        .Select(e => Path.IsPathRooted(e.FullPath) ? MakeRelative(root, e.FullPath) : e.FullPath)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .ToList();

                    await ScheduleMissingForDeletion(root, missingRelPaths, token, "<b>[2/4]</b> Scheduling missing files for deletion...");

                    LogToConsole("<b>[3/4]</b> Synchronizing final commit tree...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[3/4]</b> Synchronizing final commit tree...</color>");

                    var selectedByPath = new Dictionary<string, SvnTreeElement>(StringComparer.OrdinalIgnoreCase);
                    foreach (var item in selectedItems)
                    {
                        string rel = Path.IsPathRooted(item.FullPath) ? MakeRelative(root, item.FullPath) : item.FullPath;
                        if (string.Equals(rel, ".svn-root", StringComparison.Ordinal))
                            rel = ".";
                        string norm = NormalizeRelativeTarget(rel);
                        if (string.IsNullOrWhiteSpace(norm))
                        {
                            LogToConsole($"<color={SVNColors.Warning}>[Warning] Invalid path skipped: {item.FullPath}</color>");
                            continue;
                        }
                        if (!selectedByPath.ContainsKey(norm))
                            selectedByPath[norm] = item;
                    }

                    if (selectedByPath.Count == 0)
                    {
                        LogToConsole($"<color={SVNColors.Warning}>No valid commit paths.</color>");
                        return;
                    }

                    var expandedLeafPaths = new HashSet<string>(selectedByPath.Keys, StringComparer.OrdinalIgnoreCase);
                    bool singleFolderSelection = selectedItems.Count == 1 && selectedItems[0].IsFolder;

                    if (singleFolderSelection)
                    {
                        var leaf = selectedItems[0];
                        string leafRel = NormalizeRelativeTarget(Path.IsPathRooted(leaf.FullPath) ? MakeRelative(root, leaf.FullPath) : leaf.FullPath);

                        if (!string.IsNullOrWhiteSpace(leafRel) && leafRel != ".")
                        {
                            string fullNative = Path.Combine(root, leafRel.Replace('/', Path.DirectorySeparatorChar));
                            if (Directory.Exists(fullNative))
                            {
                                LogToConsole($"<color={SVNColors.Dim}>Single folder selected ({leafRel}) - expanding to its pending children...</color>");
                                SetCommitCurrentFileText($"<color={SVNColors.Info}>[3/4] Expanding selected folder: {leafRel}</color>");

                                foreach (var el in allElements)
                                {
                                    if (el == null || string.IsNullOrWhiteSpace(el.FullPath)) continue;
                                    if (!PreProcessStatuses.Contains(el.Status ?? "")) continue;

                                    string elRel = NormalizeRelativeTarget(Path.IsPathRooted(el.FullPath) ? MakeRelative(root, el.FullPath) : el.FullPath);
                                    if (string.IsNullOrWhiteSpace(elRel)) continue;

                                    if (elRel.StartsWith(leafRel + "/", StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (expandedLeafPaths.Add(elRel))
                                        {
                                            if (!selectedByPath.ContainsKey(elRel))
                                                selectedByPath[elRel] = el;
                                        }
                                    }
                                }

                                bool hasLoadedChildren = expandedLeafPaths.Any(p =>
                                    !string.Equals(p, leafRel, StringComparison.OrdinalIgnoreCase) &&
                                    p.StartsWith(leafRel + "/", StringComparison.OrdinalIgnoreCase));

                                if (!hasLoadedChildren)
                                {
                                    LogToConsole($"<color={SVNColors.Dim}>No children loaded in tree - fetching fresh svn status for '{leafRel}'...</color>");
                                    SetCommitCurrentFileText($"<color={SVNColors.Info}>[3/4] Scanning folder: {leafRel}</color>");

                                    try
                                    {
                                        var freshStatus = await SvnRunner.GetFullStatusDictionaryAsync(root);
                                        bool hasConflict = false;
                                        var freshChildren = new List<(string norm, string status)>();

                                        foreach (var kv in freshStatus)
                                        {
                                            string rel = MakeRelative(root, kv.Key);
                                            if (string.IsNullOrWhiteSpace(rel)) continue;
                                            string norm = NormalizeRelativeTarget(rel);
                                            if (string.IsNullOrWhiteSpace(norm)) continue;
                                            if (!norm.StartsWith(leafRel + "/", StringComparison.OrdinalIgnoreCase)) continue;

                                            string st = kv.Value.status ?? "";
                                            if (st.IndexOf('C') >= 0) { hasConflict = true; continue; }
                                            if (!PreProcessStatuses.Contains(st)) continue;

                                            freshChildren.Add((norm, st));
                                        }

                                        if (hasConflict)
                                        {
                                            LogToConsole($"<color={SVNColors.Error}><b>COMMIT BLOCKED</b> - folder '{leafRel}' contains unresolved conflict(s).</color>");
                                            LogToConsole($"<color={SVNColors.Warning}>Resolve them first, then retry.</color>");
                                            PostToMainThread(() => { try { svnManager?.PanelHandler?.Button_OpenResolve(); } catch { } });
                                            return;
                                        }

                                        foreach (var (norm, st) in freshChildren)
                                        {
                                            if (expandedLeafPaths.Add(norm))
                                            {
                                                if (!selectedByPath.ContainsKey(norm))
                                                {
                                                    selectedByPath[norm] = new SvnTreeElement
                                                    {
                                                        FullPath = norm,
                                                        Status = st,
                                                        IsChecked = true
                                                    };
                                                }
                                            }
                                        }

                                        if (freshChildren.Count == 0)
                                        {
                                            LogToConsole($"<color={SVNColors.Dim}>Folder '{leafRel}' has no pending children - committing folder entry only.</color>");
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        LogToConsole($"<color={SVNColors.Warning}>Folder expansion warning: {ex.Message} - proceeding with folder entry only.</color>");
                                    }
                                }
                            }
                        }
                    }

                    var finalTargets = InjectMissingParentPaths(expandedLeafPaths, allElements);

                    var deleteStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "!", "D" };
                    var missingOnDisk = new List<string>();
                    var actualTargets = new List<string>();
                    int checkedTargetCount = 0;
                    long lastTargetUiTick = 0;

                    foreach (var t in finalTargets)
                    {
                        checkedTargetCount++;
                        long nowTick = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                        if (nowTick - lastTargetUiTick >= CommitUiThrottleMs || checkedTargetCount == finalTargets.Count)
                        {
                            lastTargetUiTick = nowTick;
                            SetCommitCurrentFileText(
                                $"<color={SVNColors.Info}>[3/4] Checking [{checkedTargetCount}/{finalTargets.Count}]: {t}</color>");
                            await Task.Yield();
                            token.ThrowIfCancellationRequested();
                        }

                        string fullNative = Path.Combine(root, t.Replace('/', Path.DirectorySeparatorChar));
                        bool exists = File.Exists(fullNative) || Directory.Exists(fullNative);

                        selectedByPath.TryGetValue(t, out var match);
                        bool isDelete = match != null && deleteStatuses.Contains(match.Status);

                        if (exists || isDelete)
                            actualTargets.Add(t);
                        else
                            missingOnDisk.Add(t);
                    }

                    if (missingOnDisk.Count > 0)
                    {
                        LogToConsole($"<color={SVNColors.Warning}>Warning: {missingOnDisk.Count} selected path(s) missing on disk - skipped.</color>");
                    }

                    if (actualTargets.Count == 0)
                    {
                        LogToConsole($"<color={SVNColors.Warning}>No existing targets left to commit.</color>");
                        return;
                    }

                    var fileTargets = actualTargets
                        .Where(t => !Directory.Exists(Path.Combine(root, t.Replace('/', Path.DirectorySeparatorChar))))
                        .ToList();
                    var dirTargets = actualTargets.Except(fileTargets).ToList();

                    string dirsPart = dirTargets.Count > 0 ? $" + {dirTargets.Count} folder(s) [structure]" : "";
                    LogToConsole($"<color={SVNColors.Header}>Commit targets: {fileTargets.Count} file(s){dirsPart} = {actualTargets.Count} total</color>");
                    SetCommitCurrentFileText($"<color={SVNColors.Info}>[3/4] Prepared {actualTargets.Count} commit target(s).</color>");

                    PostToMainThread(() =>
                    {
                        if (svnUI?.CommitCurrentFileText == null) return;

                        string countPart = dirTargets.Count > 0
                            ? $"{fileTargets.Count} file(s) + {dirTargets.Count} folder(s) = {actualTargets.Count} total"
                            : $"{fileTargets.Count} file(s)";

                        svnUI.CommitCurrentFileText.text =
                            $"<color={SVNColors.Header}><b>Queued</b></color> " +
                            $"<color={SVNColors.Info}>{countPart}</color>  " +
                            $"<size=85%><color={SVNColors.Dim}>waiting for server...</color></size>";
                    });

                    string addTargetsFile = Path.Combine(Path.GetTempPath(), $"svn_commit_add_{Guid.NewGuid():N}.txt");
                    try
                    {
                        var ignoreModule = svnManager?.GetModule<SVNIgnore>();

                        var toAdd = actualTargets
                            .Where(t => selectedByPath.TryGetValue(t, out var el) && el.Status == "?")
                            .Where(t =>
                            {
                                string fullNative = Path.Combine(root, t.Replace('/', Path.DirectorySeparatorChar));
                                return File.Exists(fullNative) || Directory.Exists(fullNative);
                            })
                            .Where(t =>
                            {
                                if (ignoreModule == null) return true;
                                try { return !ignoreModule.IsPathIgnoredLocally(t); }
                                catch { return true; }
                            }).ToList();

                        if (toAdd.Count > 0)
                        {
                            SetCommitCurrentFileText($"<color={SVNColors.Info}>[3/4] Adding {toAdd.Count} selected new item(s) to SVN...</color>");
                            await Task.Run(() => File.WriteAllLines(addTargetsFile, toAdd, new UTF8Encoding(false)), token);
                            await RunPreparationCommandLiveAsync(
    $"add --parents --targets \"{addTargetsFile}\"",
    root,
    token,
    "[3/4] Adding to SVN");
                        }
                    }
                    finally
                    {
                        TryDeleteFile(addTargetsFile);
                    }

                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[4/4]</b> Sending {actualTargets.Count} target(s) to server...</color>");
                    ShowProgressBar(0.02f);

                    try
                    {
                        await CommitTargetsLiveAsync(root, actualTargets, msgFile, token, actualTargets.Count);
                        UpdateProgress(1.0f);

                        SVNStatus.ClearLockCache();
                        svnManager.DiskChangesDetected = true;

                        PostToMainThread(() =>
                        {
                            if (svnUI.CommitMessageInput != null)
                                svnUI.CommitMessageInput.text = "";
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        LogToConsole($"<color={SVNColors.Error}><b>[ABORTED]</b> Commit cancelled.</color>");
                        RunPostCancelCleanup(root);
                    }
                    catch (Exception ex)
                    {
                        if (ex.Message.Contains("E160037"))
                        {
                            LogToConsole($"<color={SVNColors.Error}><b>[LOCK ERROR]</b> SVN cannot verify a lock on a committed file (E160037).</color>");
                            LogToConsole($"<color={SVNColors.Warning}>A file is probably locked by another user, or the working copy has stale lock data.</color>");
                            LogToConsole($"<color={SVNColors.Warning}>Fix:</color>");
                            LogToConsole($"<color={SVNColors.Warning}>  1. Open the Lock panel and check which file is locked.</color>");
                            LogToConsole($"<color={SVNColors.Warning}>  2. Release or steal the lock, then retry the commit.</color>");
                            LogToConsole($"<color={SVNColors.Warning}>  3. If the lock is stale, run 'svn cleanup' from terminal first.</color>");
                        }
                        else if (ex.Message.Contains("E155015"))
                        {
                            LogToConsole($"<color={SVNColors.Warning}><b>[BLOCKED]</b> Commit failed - unresolved conflict(s) remain.</color>");
                            LogToConsole($"<color={SVNColors.Warning}>Use the Resolve panel to fix them, then retry.</color>");
                        }
                        else
                        {
                            LogToConsole($"<color={SVNColors.Warning}>Error:</color> {ex.Message}");
                        }
                    }
                }
                finally
                {
                    ClearCommitCts(localCts);
                    HideProgressBar();
                    TryDeleteFile(msgFile);
                    await SafeRefreshStatusAsync();
                }
            }
            finally
            {
                ExitProcessing();
            }
        }

        private void RunPostCancelCleanup(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500).ConfigureAwait(false);
                    await SvnRunner.RunAsync("cleanup", root, true, CancellationToken.None).ConfigureAwait(false);

                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        LogToConsole($"<color={SVNColors.Success}><b>[ABORTED]</b> Working copy cleaned up - ready for retry.</color>");
                    });
                }
                catch (Exception ex)
                {
                    SVNLogBridge.LogErrorToOutput($"[Commit] Post-cancel cleanup failed: {ex.Message}");
                }
            });
        }

        #endregion

        #region SVN Operations

        private async Task ScheduleMissingForDeletion(string root, IEnumerable<string> relativePaths, CancellationToken token, string stepLog = null)
        {
            if (!string.IsNullOrEmpty(stepLog))
            {
                LogToConsole(stepLog);
                SetCommitCurrentFileText(stepLog);
            }

            if (relativePaths == null)
            {
                LogToConsole($"<color={SVNColors.Success}>No missing files to delete.</color>");
                SetCommitCurrentFileText($"<color={SVNColors.Success}>[2/4] No missing files to delete.</color>");
                return;
            }

            var sortedPaths = relativePaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(NormalizeRelativeTarget)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p.Length)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sortedPaths.Count == 0)
            {
                LogToConsole($"<color={SVNColors.Success}>No missing files to delete.</color>");
                SetCommitCurrentFileText($"<color={SVNColors.Success}>[2/4] No missing files to delete.</color>");
                return;
            }

            var filteredDeletions = new List<string>();
            var filteredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in sortedPaths)
            {
                bool isNested = false;
                int slash = path.IndexOf('/');
                while (slash > 0)
                {
                    string parent = path.Substring(0, slash);
                    if (filteredSet.Contains(parent))
                    {
                        isNested = true;
                        break;
                    }
                    slash = path.IndexOf('/', slash + 1);
                }

                if (!isNested)
                {
                    filteredDeletions.Add(path);
                    filteredSet.Add(path);
                }
            }

            if (filteredDeletions.Count == 0)
            {
                LogToConsole($"<color={SVNColors.Success}>No missing files to delete.</color>");
                SetCommitCurrentFileText($"<color={SVNColors.Success}>[2/4] No missing files to delete.</color>");
                return;
            }

            LogToConsole($"Marking {filteredDeletions.Count} missing item(s) as deleted...");
            SetCommitCurrentFileText($"<color={SVNColors.Info}>[2/4] Scheduling {filteredDeletions.Count} missing item(s) for deletion...</color>");

            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_delete_{Guid.NewGuid():N}.txt");
            await Task.Run(() => File.WriteAllLines(targetsFile, filteredDeletions, new UTF8Encoding(false)), token);

            try
            {
                await RunPreparationCommandLiveAsync(
    $"delete --force --targets \"{targetsFile}\"",
    root,
    token,
    "[2/4] Scheduling deletion");
                SetCommitCurrentFileText($"<color={SVNColors.Success}>[2/4] Scheduled {filteredDeletions.Count} missing item(s) for deletion.</color>");
            }
            finally
            {
                TryDeleteFile(targetsFile);
            }
        }

        #endregion

        #region Commit Process

        private async Task RunPreparationCommandLiveAsync(
            string command,
            string root,
            CancellationToken token,
            string stageLabel)
        {
            await SvnRunner.RunLiveAsync(command, root, line =>
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;

                string[] segments = line.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries);

                foreach (string segment in segments)
                {
                    string entry = segment.Trim();
                    if (string.IsNullOrWhiteSpace(entry))
                        continue;

                    if (entry.StartsWith("[SVN ERROR]", StringComparison.OrdinalIgnoreCase))
                        entry = entry.Substring("[SVN ERROR]".Length).Trim();

                    int separator = entry.IndexOfAny(new[] { ' ', '\t' });
                    if (separator <= 0 || separator >= entry.Length - 1)
                        continue;

                    string action = entry.Substring(0, separator).Trim();
                    if (!string.Equals(action, "A", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action, "D", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action, "Adding", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action, "Deleting", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string path = entry.Substring(separator + 1).Trim();
                    if (string.IsNullOrWhiteSpace(path))
                        continue;

                    long nowTick = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                    if (nowTick - Interlocked.Read(ref _lastPreparationUiTick) < CommitUiThrottleMs)
                        continue;

                    Interlocked.Exchange(ref _lastPreparationUiTick, nowTick);
                    SetCommitCurrentFileText(
                        $"<color={SVNColors.Info}>{stageLabel}: {path}</color>");
                }
            }, token).ConfigureAwait(false);
        }

        private async Task<string> CommitTargetsLiveAsync(string root, IEnumerable<string> targets, string msgFilePath, CancellationToken token, int fileCount = 0)
        {
            var list = targets.Select(FormatPathForSvn)
                              .Where(x => !string.IsNullOrWhiteSpace(x))
                              .Distinct(StringComparer.OrdinalIgnoreCase)
                              .ToList();

            if (list.Count == 0)
            {
                LogToConsole($"<color={SVNColors.Warning}>No valid commit targets.</color>");
                SetCommitCurrentFileText($"<color={SVNColors.Warning}>No valid commit targets.</color>");
                return string.Empty;
            }

            if (string.IsNullOrWhiteSpace(_commitRootNormalized))
                _commitRootNormalized = NormalizeRoot(root);

            Interlocked.Exchange(ref _commitFilesProcessed, 0);
            Interlocked.Exchange(ref _commitFilesTotal, fileCount);

            LogToConsole($"<b>[4/4]</b> Sending {list.Count} target(s) to server...");
            SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[4/4]</b> Sending {list.Count} target(s) to server...</color>");

            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_targets_{Guid.NewGuid():N}.txt");
            await Task.Run(() => File.WriteAllLines(targetsFile, list, new UTF8Encoding(false)), token);

            try
            {
                string command = $"commit --depth empty --no-unlock --targets \"{targetsFile}\" -F \"{msgFilePath}\" --non-interactive";
                SetCommitCurrentFileText($"<color={SVNColors.Info}>[4/4] Waiting for SVN commit response...</color>");
                return await RunCommitProcessAsync(command, root, token);
            }
            finally
            {
                TryDeleteFile(targetsFile);
            }
        }

        private async Task<string> RunCommitProcessAsync(string command, string root, CancellationToken token)
        {
            string committedRevision = null;

            await SvnRunner.RunLiveAsync(command, root, line =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;

                var match = CommittedRevisionRegex.Match(line);
                if (match.Success)
                    committedRevision = match.Groups[1].Value;

                ProcessCommitLiveLine(line);
            }, token);

            return committedRevision != null
                ? $"Committed revision {committedRevision}"
                : "Committed successfully.";
        }

        private void ProcessCommitLiveLine(string rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) return;

            if (rawLine.IndexOf('\r') < 0 && rawLine.IndexOf('\n') < 0)
            {
                ProcessSingleCommitLine(rawLine);
                return;
            }

            string[] segments = rawLine.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
            {
                ProcessSingleCommitLine(segments[i]);
            }
        }

        private void ProcessSingleCommitLine(string rawSegment)
        {
            string line = rawSegment.Trim();
            if (string.IsNullOrWhiteSpace(line)) return;

            if (line.StartsWith("[SVN ERROR]", StringComparison.OrdinalIgnoreCase))
                line = line["[SVN ERROR]".Length..].Trim();

            if (string.IsNullOrWhiteSpace(line)) return;

            if (line.Length > 3)
            {
                const string decorative = "@*#=-_/\\|";
                int decCount = 0;
                for (int i = 0; i < line.Length; i++)
                {
                    if (decorative.IndexOf(line[i]) >= 0) decCount++;
                }
                if ((double)decCount / line.Length > 0.75) return;
            }

            // Banner SSH, bez ToLowerInvariant na kazdej linii
            if (line.IndexOf("restricted access", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("unauthorized access", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("prosecution", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("monitoring", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("by continuing, you consent", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("strictly prohibited", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("all activity on this system", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("warning! you are entering", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("you consent to monitoring", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("entering a restricted", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return;
            }

            if (line.StartsWith("Sending ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Adding ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Deleting ", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Replacing ", StringComparison.OrdinalIgnoreCase))
            {
                int spaceIndex = line.IndexOf(' ');
                if (spaceIndex < 0) return;

                string filePath = line[(spaceIndex + 1)..].Trim();

                if (filePath.StartsWith("("))
                {
                    int closeParen = filePath.IndexOf(')');
                    if (closeParen >= 0)
                        filePath = filePath[(closeParen + 1)..].Trim();
                }

                if (string.IsNullOrWhiteSpace(filePath)) return;

                filePath = filePath.Replace('\\', '/');

                string action = line.Substring(0, spaceIndex).Trim();

                switch (action)
                {
                    case "Sending": Interlocked.Increment(ref _commitUpdatedCount); break;
                    case "Adding": Interlocked.Increment(ref _commitAddedCount); break;
                    case "Deleting": Interlocked.Increment(ref _commitDeletedCount); break;
                    case "Replacing": Interlocked.Increment(ref _commitReplacedCount); break;
                }

                string actionLetter = action switch
                {
                    "Sending" => "M",
                    "Adding" => "A",
                    "Deleting" => "D",
                    "Replacing" => "R",
                    _ => "?"
                };

                int current = Interlocked.Increment(ref _commitFilesProcessed);
                int total = Volatile.Read(ref _commitFilesTotal);

                try
                {
                    string root = _commitRootNormalized ?? NormalizeRoot(svnManager.WorkingDir);
                    string native = Path.Combine(root, filePath.Replace('/', Path.DirectorySeparatorChar));
                    long size = 0;
                    if (File.Exists(native))
                    {
                        try { size = new FileInfo(native).Length; } catch { }
                    }
                    lock (_sendingFileSizes)
                    {
                        _sendingFileSizes.Add(size);
                        _sendingFilePaths.Add(filePath);
                        _sendingTotalBytes += size;
                        _sendingPrefixSums.Add(_sendingTotalBytes);
                        _sendingLetters.Add(actionLetter[0]);
                    }
                }
                catch
                {
                    lock (_sendingFileSizes)
                    {
                        _sendingFileSizes.Add(0);
                        _sendingFilePaths.Add(filePath);
                        _sendingPrefixSums.Add(_sendingTotalBytes);
                        _sendingLetters.Add(actionLetter[0]);
                    }
                }

                _lastSendingFilePath = filePath;
                _lastSendingLetter = actionLetter;
                _lastSendingCount = current;
                _lastSendingTotal = total;

                float targetProgress;
                if (total > 0)
                {
                    float sendingFraction = Math.Min(1f, (float)current / total);
                    targetProgress = 0.02f + sendingFraction * (ProgressSendingPhaseMax - 0.02f);
                }
                else
                {
                    float softFraction = (float)current / (current + 50f);
                    targetProgress = 0.02f + softFraction * (ProgressSendingPhaseMax - 0.02f);
                }

                int progressPct = (int)(targetProgress * 100);
                if (progressPct != Volatile.Read(ref _lastCommitProgressPercent))
                {
                    Interlocked.Exchange(ref _lastCommitProgressPercent, progressPct);
                    UpdateProgress(targetProgress);
                }

                long nowTick = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                if (nowTick - Interlocked.Read(ref _lastCommitUiTick) >= CommitUiThrottleMs ||
                    (total > 0 && current >= total))
                {
                    Interlocked.Exchange(ref _lastCommitUiTick, nowTick);

                    string capturedPath = filePath;
                    string capturedLetter = actionLetter;
                    int capturedCount = current;
                    int capturedTotal = total;
                    string capturedStats = BuildLiveStatsLine();
                    string letterHex = SVNColors.GetActionLetterHex(actionLetter);

                    PostToMainThread(() =>
                    {
                        if (svnUI?.CommitCurrentFileText == null) return;

                        string counterPart = capturedTotal > 0
                            ? $"[{capturedCount}/{capturedTotal}]"
                            : $"[{capturedCount}]";

                        string statsPart = string.IsNullOrEmpty(capturedStats)
                            ? ""
                            : $" | {capturedStats}";

                        svnUI.CommitCurrentFileText.text =
                            $"<color={letterHex}><b>[{capturedLetter}]</b></color> " +
                            $"<color={SVNColors.Info}>{counterPart}</color> " +
                            $"<color={SVNColors.Info}>{capturedPath}</color>" +
                            statsPart;
                    });
                }

                return;
            }

            if (line.StartsWith("Transmitting file data", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Exchange(ref _transmittingPhaseLogged, 1) == 0)
                    LogToConsole($"<color={SVNColors.Header}>Transmitting data...</color>");

                string dotsPart = line.Substring("Transmitting file data".Length).Trim();
                int dots = 0;
                for (int i = 0; i < dotsPart.Length; i++)
                {
                    if (dotsPart[i] == '.') dots++;
                }

                if (dots == 0) return;

                // Duplikat snapshotu z Pump partial-emit, ignoruj
                if (dots == _lastTransmittingDots) return;
                _lastTransmittingDots = dots;
                Interlocked.Exchange(ref _transmittingDotsCount, dots);

                int totalDots = dots;
                long bytesSent = 0;
                long bytesTotal = 0;
                int sendingCount = 0;
                string currentFile = null;
                string currentLetter = null;
                int currentIndex = 0;

                lock (_sendingFileSizes)
                {
                    sendingCount = _sendingFileSizes.Count;
                    bytesTotal = _sendingTotalBytes;

                    // O(1) zamiast petli sumujacej od zera przy kazdej kropce
                    if (totalDots > 0 && totalDots <= sendingCount && _sendingPrefixSums.Count == sendingCount)
                    {
                        bytesSent = _sendingPrefixSums[totalDots - 1];
                    }
                    else if (totalDots > 0 && totalDots <= sendingCount)
                    {
                        int limit = Math.Min(totalDots, sendingCount);
                        for (int i = 0; i < limit; i++)
                            bytesSent += _sendingFileSizes[i];
                    }
                    else
                    {
                        bytesSent = bytesTotal;
                    }

                    if (_sendingFilePaths.Count > 0 && totalDots > 0)
                    {
                        int fileIndex = Math.Min(totalDots - 1, _sendingFilePaths.Count - 1);
                        if (fileIndex >= 0 && fileIndex < _sendingFilePaths.Count)
                        {
                            currentFile = _sendingFilePaths[fileIndex];
                            currentIndex = fileIndex + 1;

                            if (fileIndex < _sendingLetters.Count)
                            {
                                currentLetter = _sendingLetters[fileIndex].ToString();
                            }
                            else
                            {
                                // Fallback, gdyby lista liter byla pusta
                                if (fileIndex < _commitAddedCount)
                                    currentLetter = "A";
                                else if (fileIndex < _commitAddedCount + _commitUpdatedCount)
                                    currentLetter = "M";
                                else if (fileIndex < _commitAddedCount + _commitUpdatedCount + _commitDeletedCount)
                                    currentLetter = "D";
                                else
                                    currentLetter = "R";
                            }
                        }
                    }
                }

                float transmittingFraction = bytesTotal > 0
                    ? Math.Min(1f, (float)bytesSent / bytesTotal)
                    : 0f;
                float progress = ProgressSendingPhaseMax + transmittingFraction * (ProgressTransmittingPhase - ProgressSendingPhaseMax);
                int progressPct = (int)(progress * 100);
                if (progressPct != Volatile.Read(ref _lastTransmittingProgressPct))
                {
                    Interlocked.Exchange(ref _lastTransmittingProgressPct, progressPct);
                    UpdateProgress(progress);
                }

                // Throttle UI kropek, max 1 aktualizacja na 150 ms, poza finalna
                long nowTick = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                bool isFinal = sendingCount > 0 && totalDots >= sendingCount;
                if (!isFinal && nowTick - Interlocked.Read(ref _lastTransmittingUiTick) < 150) return;
                Interlocked.Exchange(ref _lastTransmittingUiTick, nowTick);

                int percent = bytesTotal > 0 ? (int)(bytesSent * 100 / bytesTotal) : 0;
                string bytesPart = bytesTotal > 0
                    ? $"{FormatBytes(bytesSent)} / {FormatBytes(bytesTotal)} ({percent}%)"
                    : $"{totalDots} transmitted";

                int capturedTotal = _lastSendingTotal;
                string capturedFile = currentFile;
                string capturedLetter = currentLetter;
                int capturedIndex = currentIndex;
                string capturedBytes = bytesPart;
                string capturedStats = BuildLiveStatsLine();

                PostToMainThread(() =>
                {
                    if (svnUI?.CommitCurrentFileText == null) return;

                    if (!string.IsNullOrEmpty(capturedFile))
                    {
                        string counterPart = capturedTotal > 0
                            ? $"[{capturedIndex}/{capturedTotal}]"
                            : $"[{capturedIndex}]";

                        string statsPart = string.IsNullOrEmpty(capturedStats) ? "" : $" | {capturedStats}";
                        string letterHex = SVNColors.GetActionLetterHex(capturedLetter);

                        svnUI.CommitCurrentFileText.text =
                            $"<color={SVNColors.Header}><b>Sending:</b></color> " +
                            $"<color={letterHex}>[{capturedLetter}]</color> " +
                            $"<color={SVNColors.Info}>{counterPart}</color> " +
                            $"<color={SVNColors.Info}>{capturedFile}</color>  " +
                            $"<color={SVNColors.Accent}><b>{capturedBytes}</b></color>" +
                            statsPart;
                    }
                    else
                    {
                        svnUI.CommitCurrentFileText.text =
                            $"<color={SVNColors.Header}><b>Uploading data to server...</b></color>  " +
                            $"<color={SVNColors.Accent}><b>{capturedBytes}</b></color>";
                    }
                });
                return;
            }

            if (line.StartsWith("Committing transaction", StringComparison.OrdinalIgnoreCase))
            {
                UpdateProgress(ProgressCommittingPhase);
                LogToConsole($"<color={SVNColors.Warning}><b>Finalizing commit...</b></color>");

                string lastFile = _lastSendingFilePath;
                string lastLetter = _lastSendingLetter;
                int lastTotal = _lastSendingTotal;
                int lastCount = _lastSendingCount;
                string stats = BuildLiveStatsLine();
                string letterHex = SVNColors.GetActionLetterHex(lastLetter);

                PostToMainThread(() =>
                {
                    if (svnUI?.CommitCurrentFileText == null) return;

                    if (!string.IsNullOrEmpty(lastFile))
                    {
                        string counterPart = lastTotal > 0
                            ? $"[{lastCount}/{lastTotal}]"
                            : $"[{lastCount}]";

                        string statsPart = string.IsNullOrEmpty(stats) ? "" : $" | {stats}";

                        svnUI.CommitCurrentFileText.text =
                            $"<color={SVNColors.Warning}><b>Finalizing:</b></color> " +
                            $"<color={letterHex}>[{lastLetter}]</color> " +
                            $"<color={SVNColors.Info}>{counterPart}</color> " +
                            $"<color={SVNColors.Info}>{lastFile}</color>  " +
                            $"<color={SVNColors.Warning}><b>Finalizing...</b></color>" +
                            statsPart;
                    }
                    else
                    {
                        svnUI.CommitCurrentFileText.text =
                            $"<color={SVNColors.Warning}><b>Finalizing commit transaction...</b></color>";
                    }
                });
                return;
            }

            if (line.StartsWith("Committed revision", StringComparison.OrdinalIgnoreCase))
            {
                UpdateProgress(1.0f);

                int totalProcessed = Volatile.Read(ref _commitFilesProcessed);

                LogToConsole($"<color={SVNColors.Success}><b>[SUCCESS] {line}</b></color>");

                if (totalProcessed > 0)
                    LogToConsole($"<color={SVNColors.Success}>Files committed: <b>{totalProcessed}</b> - </color>{BuildLiveStatsLine()}");

                string stats = BuildLiveStatsLine();
                PostToMainThread(() =>
                {
                    if (svnUI?.CommitCurrentFileText == null) return;

                    string statsPart = string.IsNullOrEmpty(stats) ? "" : $" | {stats}";

                    svnUI.CommitCurrentFileText.text =
                        $"<color={SVNColors.Success}><b>Success:</b></color> " +
                        $"<color={SVNColors.Success}>{line}</color>" +
                        statsPart;
                });
                return;
            }

            if (line.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
            {
                LogToConsole($"<color={SVNColors.Error}><b>{line}</b></color>");
            }
        }

        private void ResetCommitCounters()
        {
            _commitActive = false;
            _sendingPhaseLogged = 0;
            _transmittingPhaseLogged = 0;
            _addingDeletingPhaseLogged = 0;
            _sentCount = 0;
            _addedDeletedCount = 0;
            Interlocked.Exchange(ref _transmittingDotsCount, 0);
            Interlocked.Exchange(ref _commitFilesProcessed, 0);
            Interlocked.Exchange(ref _commitFilesTotal, 0);
            Interlocked.Exchange(ref _commitAddedCount, 0);
            Interlocked.Exchange(ref _commitDeletedCount, 0);
            Interlocked.Exchange(ref _commitUpdatedCount, 0);
            Interlocked.Exchange(ref _commitReplacedCount, 0);
            _lastCommitUiTick = 0;
            _lastPreparationUiTick = 0;
            _lastCommitProgressPercent = -1;
            _lastSendingFilePath = null;
            _lastSendingLetter = null;
            _lastSendingCount = 0;
            _lastSendingTotal = 0;
            _lastAddedDeletingTotal = 0;
            _sendingTotalBytes = 0;
            _committedRevision = -1;
            _commitHadError = false;

            lock (_sendingFileSizes)
            {
                _sendingFileSizes.Clear();
                _sendingFilePaths.Clear();
                _sendingPrefixSums.Clear();
                _sendingLetters.Clear();
            }

            _lastTransmittingDots = 0;
            _lastTransmittingUiTick = 0;
            _lastTransmittingProgressPct = -1;
            _commitRootNormalized = null;
            _commitLockOwner = null;
            _commitProgress = 0f;
        }

        private string BuildLiveStatsLine()
        {
            int a = Volatile.Read(ref _commitAddedCount);
            int m = Volatile.Read(ref _commitUpdatedCount);
            int d = Volatile.Read(ref _commitDeletedCount);
            int r = Volatile.Read(ref _commitReplacedCount);

            var parts = new List<string>(4);
            if (a > 0) parts.Add($"<color={SVNColors.StatusAdded}>A:{a}</color>");
            if (m > 0) parts.Add($"<color={SVNColors.StatusModified}>M:{m}</color>");
            if (d > 0) parts.Add($"<color={SVNColors.StatusDeleted}>D:{d}</color>");
            if (r > 0) parts.Add($"<color={SVNColors.StatusReplaced}>R:{r}</color>");

            return parts.Count > 0 ? string.Join("  ", parts) : "";
        }

        #endregion

        #region UI

        private void ClearCommitConsole() => PostToMainThread(() =>
        {
            if (svnUI?.CommitConsoleContent != null)
                svnUI.CommitConsoleContent.text = "";
        });

        private void ClearCommitUI()
        {
            var statusModule = svnManager?.GetModule<SVNStatus>();
            if (statusModule != null)
            {
                statusModule.ClearTreeAndCache();
                return;
            }

            PostToMainThread(() =>
            {
                svnUI?.SvnTreeView?.ClearView();
                svnUI?.SVNCommitTreeDisplay?.ClearView();

                if (svnUI?.TreeDisplay != null)
                    SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "", "TREE", append: false);
                if (svnUI?.CommitTreeDisplay != null)
                    SVNLogBridge.UpdateUIField(svnUI.CommitTreeDisplay, "", "COMMIT_TREE", append: false);
            });
        }

        private void ShowProgressBar(float initialValue) => PostToMainThread(() =>
        {
            if (svnUI.OperationProgressBar == null) return;
            svnUI.OperationProgressBar.gameObject.SetActive(true);
            svnUI.OperationProgressBar.value = Mathf.Clamp01(initialValue);
        });

        private void UpdateProgress(float value) => PostToMainThread(() =>
        {
            if (svnUI.OperationProgressBar != null)
                svnUI.OperationProgressBar.value = Mathf.Clamp01(value);
        });

        private void HideProgressBar() => PostToMainThread(() =>
        {
            if (svnUI.OperationProgressBar != null)
            {
                svnUI.OperationProgressBar.value = 0f;
                svnUI.OperationProgressBar.gameObject.SetActive(false);
            }
        });

        private void SetCommitCurrentFileText(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            PostToMainThread(() =>
            {
                if (svnUI?.CommitCurrentFileText != null)
                    svnUI.CommitCurrentFileText.text = message;
            });
        }

        private void LogToConsole(string msg)
        {
            string normalized = msg?.Trim() ?? "";
            if (string.IsNullOrEmpty(normalized)) return;

            PostToMainThread(() =>
            {
                if (svnUI?.CommitConsoleContent != null)
                    SVNLogBridge.UpdateUIField(svnUI.CommitConsoleContent, normalized + "\n", append: true);
            });
        }

        #endregion

        #region Status Refresh / Cleanup

        private async Task SafeRefreshStatusAsync()
        {
            if (svnManager == null || string.IsNullOrWhiteSpace(svnManager.WorkingDir)) return;

            try
            {
                var statusModule = svnManager.GetModule<SVNStatus>();
                if (statusModule == null)
                {
                    try { await svnManager.RefreshStatus().ConfigureAwait(false); } catch { }
                    return;
                }

                PostToMainThread(() =>
                {
                    try
                    {
                        if (svnUI.TreeDisplay != null)
                            SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, "", "TREE", append: false);
                        if (svnUI.CommitTreeDisplay != null)
                            SVNLogBridge.UpdateUIField(svnUI.CommitTreeDisplay, "", "COMMIT_TREE", append: false);
                    }
                    catch { }
                });

                try
                {
                    await statusModule.ExecuteRefreshWithAutoExpand().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    SVNLogBridge.LogError($"[Commit] ExecuteRefreshWithAutoExpand failed: {ex.Message} - fallback to RefreshStatus");
                    try { await svnManager.RefreshStatus().ConfigureAwait(false); } catch { }
                }
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Commit] Background refresh failed: {ex.Message}");
            }
        }

        private async Task<bool> CleanupWorkingCopy(string root, CancellationToken token, string stepLog = null)
        {
            string displayStep = !string.IsNullOrEmpty(stepLog)
                ? stepLog
                : "<b>[1/4]</b> Cleaning up database...";

            LogToConsole(displayStep);
            SetCommitCurrentFileText(displayStep);

            try
            {
                await SvnRunner.RunAsync("cleanup", root, false, token);
                LogToConsole($"<color={SVNColors.Success}>Cleanup complete</color>");
                SetCommitCurrentFileText($"<color={SVNColors.Success}>[1/4] Cleanup complete.</color>");
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogToConsole($"<color={SVNColors.Warning}><b>[Warning]</b> Cleanup failed ({ex.Message}) - proceeding with commit anyway.</color>");
                return true;
            }
        }

        #endregion

        #region Utility

        private string NormalizeRoot(string root) =>
            string.IsNullOrWhiteSpace(root) ? string.Empty : root.Replace('\\', '/').TrimEnd('/');

        private string NormalizeRelativeTarget(string path) =>
            string.IsNullOrWhiteSpace(path) ? null : path.Replace('\\', '/').Trim().Trim('/');

        private void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        #endregion
    }
}