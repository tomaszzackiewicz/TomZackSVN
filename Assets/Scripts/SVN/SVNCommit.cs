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
    public sealed class SVNCommit : SVNBase, IDisposable
    {
        private readonly object _stateSync = new();
        private readonly object _statsCacheLock = new();

        private CancellationTokenSource _commitCTS;
        private int _processingFlag;
        private int _disposed;

        private int _commitFilesProcessed;
        private int _commitFilesTotal;

        private int _commitAddedCount;
        private int _commitDeletedCount;
        private int _commitUpdatedCount;
        private int _commitReplacedCount;

        private static readonly System.Diagnostics.Stopwatch CommitClock =
    System.Diagnostics.Stopwatch.StartNew();

        private string _cachedLiveStatsLine = string.Empty;
        private int _cachedStatsA = -1;
        private int _cachedStatsM = -1;
        private int _cachedStatsD = -1;
        private int _cachedStatsR = -1;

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

        private const float ProgressSendingPhaseMax = 0.40f;
        private const float ProgressTransmittingPhase = 0.98f;
        private const float ProgressCommittingPhase = 0.99f;

        private const double BytesConversionFactor = 1024.0;

        private const string DisplayStatuses = "MADR?!C~";
        private const string PreProcessStatuses = "MADR?!";

        private static readonly Regex CommittedRevisionRegex =
            new(@"Committed revision\s+(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SanitizeMessageRegex =
            new(@"[\uFEFF\u200B-\u200D\u202A-\u202E\u2060-\u2069\x00-\x08\x0B\x0C\x0E-\x1F\x7F]", RegexOptions.Compiled);

        public SVNCommit(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();

            PostToMainThreadSafe(() =>
            {
                if (svnUI?.OperationProgressBar != null)
                    svnUI.OperationProgressBar.gameObject.SetActive(false);
            });
        }

        private bool IsInactive() => Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown;

        private static string QuoteSvnArg(string value) =>
            $"\"{SVNShared.EscapeSvnArg(value ?? string.Empty)}\"";

        private void PostToMainThreadSafe(Action action)
        {
            if (action == null || IsInactive()) return;

            PostToMainThread(() =>
            {
                if (IsInactive()) return;
                action();
            });
        }

        #region Processing Guard / Dispose

        private bool TryEnterProcessing()
        {
            if (IsInactive()) return false;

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
            GC.SuppressFinalize(this);
        }

        #endregion

        #region Path Helpers

        private static string MakeRelative(string root, string path)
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

        private static string FormatPathForSvn(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            return path.Replace('\\', '/').Trim();
        }

        private static string ResolvePhysicalPath(string root, string path)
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

        private static string FormatCommitSize(long bytes)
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

        private List<string> GetUnresolvedConflicts()
        {
            var result = new List<string>();
            var dict = svnManager?.CurrentStatusDict;
            if (dict == null || dict.Count == 0) return result;

            foreach (var kv in dict)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                string status = kv.Value.status ?? string.Empty;
                if (status.IndexOf('C') >= 0)
                    result.Add(kv.Key);
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        private async Task<bool> AbortIfConflictsPresentAsync(string operationName, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var conflicts = GetUnresolvedConflicts();

            if (conflicts.Count == 0 &&
                (svnManager?.CurrentStatusDict == null || svnManager.CurrentStatusDict.Count == 0))
            {
                try
                {
                    string root = NormalizeRoot(svnManager?.WorkingDir);
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        string raw = await SvnRunner.RunAsync("status", root, false, token).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(raw))
                        {
                            using var reader = new StringReader(raw);
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (line.StartsWith("Performing status on external item", StringComparison.Ordinal) ||
                                    line.StartsWith("Status against revision", StringComparison.Ordinal) ||
                                    line.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                if (line.Length < 8) continue;
                                char item = line[0];
                                char prop = line[1];
                                char tree = line.Length > 6 ? line[6] : ' ';
                                if (item == 'C' || prop == 'C' || tree == 'C')
                                {
                                    string pathPart = line.Length > 8 ? line.Substring(8).Trim() : line.Trim();
                                    if (!string.IsNullOrWhiteSpace(pathPart))
                                        conflicts.Add(pathPart);
                                }
                            }
                            conflicts.Sort(StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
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

            PostToMainThreadSafe(() =>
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
            PostToMainThreadSafe(() =>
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
                        break;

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
            if (string.IsNullOrWhiteSpace(fullPath)) return string.Empty;
            return fullPath.Replace('\\', '/').Trim().Trim('/');
        }

        #endregion

        #region Cancellation

        public void CancelOperation()
        {
            if (IsInactive()) return;

            var cts = Volatile.Read(ref _commitCTS);
            if (cts == null || Volatile.Read(ref _processingFlag) == 0) return;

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
            if (localCts == null) return;
            if (Interlocked.CompareExchange(ref _commitCTS, null, localCts) == localCts)
                SVNShared.CancelAndDisposeLater(localCts);
        }

        #endregion

        #region Preview / List

        public async void ShowWhatWillBeCommitted()
        {
            if (IsInactive() || !TryEnterProcessing()) return;
            try { await ShowWhatWillBeCommittedAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] ShowWhatWillBeCommitted failed: {ex.Message}"); }
            finally { ExitProcessing(); }
        }

        private async Task ShowWhatWillBeCommittedAsync()
        {
            string root = NormalizeRoot(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root)) return;

            var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root).ConfigureAwait(false);
            if (IsInactive()) return;

            var commitables = statusDict.Where(x => DisplayStatuses.Contains(x.Value.status ?? string.Empty)).ToList();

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

            PostToMainThreadSafe(() => SVNLogBridge.UpdateUIField(svnUI?.CommitConsoleContent, sb.ToString(), append: true));
        }

        public async void RefreshCommitList()
        {
            if (IsInactive() || !TryEnterProcessing()) return;

            try { await RefreshCommitListAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] RefreshCommitList failed: {ex.Message}"); }
            finally { ExitProcessing(); }
        }

        private async Task RefreshCommitListAsync()
        {
            string root = NormalizeRoot(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
            {
                RenderCommitList(null, 0);
                return;
            }

            var statusDict = await SVNStatus.GetChangesDictionaryAsync(root, true).ConfigureAwait(false);
            if (IsInactive()) return;

            var items = statusDict
                .Where(x => DisplayStatuses.Contains(x.Value.Status ?? string.Empty))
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
            }).ConfigureAwait(false);

            RenderCommitList(items, totalSize);
        }

        public void RenderCommitList(List<SvnTreeElement> items, long totalSize)
        {
            if (IsInactive()) return;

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

            PostToMainThreadSafe(() => SVNLogBridge.UpdateUIField(svnUI?.CommitConsoleContent, uiOutput, append: false));
        }

        #endregion

        #region Revert Missing

        public async void ExecuteRevertAllMissing()
        {
            if (IsInactive() || !TryEnterProcessing()) return;

            try
            {
                await RevertAllMissingAsync().ConfigureAwait(false);
                LogToConsole($"<color={SVNColors.Success}><b>[System]</b> Repair process finished.</color>");
            }
            catch (OperationCanceledException) { }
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
            string root = NormalizeRoot(svnManager?.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
            {
                LogToConsole($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                return;
            }

            var localCts = new CancellationTokenSource();
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _commitCTS, localCts));
            CancellationToken token = localCts.Token;

            try
            {
                LogToConsole("<b>[Revert]</b> Starting recovery of missing files...");

                string rawStatus = await SvnRunner.RunAsync("status", root, false, token).ConfigureAwait(false);
                var filesToRevert = new List<string>();

                using (var reader = new StringReader(rawStatus ?? string.Empty))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        token.ThrowIfCancellationRequested();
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
                    token.ThrowIfCancellationRequested();
                    if (IsInactive()) return;

                    var batch = filesToRevert.Skip(i).Take(batchSize).Select(QuoteSvnArg);
                    string command = "revert --depth infinity " + string.Join(" ", batch);
                    await SvnRunner.RunAsync(command, root, false, token).ConfigureAwait(false);
                }

                var statusModule = svnManager.GetModule<SVNStatus>();
                statusModule?.ClearTreeAndCache();

                PostToMainThreadSafe(() =>
                {
                    if (svnUI?.TreeDisplay != null)
                        SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, string.Empty, "TREE", append: false);
                    if (svnUI?.CommitTreeDisplay != null)
                        SVNLogBridge.UpdateUIField(svnUI.CommitTreeDisplay, string.Empty, "COMMIT_TREE", append: false);
                });

                if (statusModule != null)
                    await statusModule.ExecuteRefreshWithAutoExpand().ConfigureAwait(false);

                LogToConsole($"<color={SVNColors.Success}><b>SUCCESS!</b> Missing files restored.</color>");
            }
            finally
            {
                ClearCommitCts(localCts);
            }
        }

        #endregion

        #region Commit Entry Points

        public async void CommitSelected()
        {
            if (IsInactive() || Volatile.Read(ref _processingFlag) != 0) return;

            string rawMessage = svnUI?.CommitMessageInput?.text;
            string message = SanitizeCommitMessage(rawMessage);

            if (string.IsNullOrWhiteSpace(message))
            {
                LogToConsole($"<color={SVNColors.Warning}>Error:</color> Please enter a commit message!");
                return;
            }

            List<SvnTreeElement> snapshot = null;
            try
            {
                var current = svnManager?.GetModule<SVNStatus>()?.GetCurrentData();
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

            try { await ExecuteCommitSelected(message, snapshot).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] CommitSelected failed: {ex.Message}"); }
        }

        public async void CommitAll()
        {
            if (IsInactive() || Volatile.Read(ref _processingFlag) != 0) return;
            try { await CommitAllAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SVNLogBridge.LogError($"[Commit] CommitAll failed: {ex.Message}"); }
        }

        #endregion

        #region Commit All

        private async Task CommitAllAsync()
        {
            if (!TryEnterProcessing()) return;

            bool shouldRefreshAfterExit = false;

            try
            {
                string rawMessage = svnUI?.CommitMessageInput?.text;
                string message = SanitizeCommitMessage(rawMessage);

                if (string.IsNullOrWhiteSpace(message))
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> Commit message is empty!");
                    return;
                }

                string root = NormalizeRoot(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                    return;
                }

                var localCts = new CancellationTokenSource();
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _commitCTS, localCts));
                CancellationToken token = localCts.Token;

                if (await AbortIfConflictsPresentAsync("Commit All", token).ConfigureAwait(false))
                    return;

                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string msgFile = Path.Combine(Path.GetTempPath(), $"svn_msg_{Guid.NewGuid():N}.txt");

                ClearCommitConsole();
                ResetCommitCounters();
                lock (_stateSync) { _commitRootNormalized = root; }
                SetCommitCurrentFileText($"<color={SVNColors.Header}><b>Preparing Commit All...</b></color>");

                try
                {
                    await WriteTextTempFileAsync(msgFile, message, token).ConfigureAwait(false);
                    shouldRefreshAfterExit = true;

                    LogToConsole("<b>Initiating Commit All...</b>");

                    bool cleanupOk = await CleanupWorkingCopy(root, token, "<b>[1/4]</b> Cleaning up working copy...").ConfigureAwait(false);
                    if (!cleanupOk) return;

                    LogToConsole("<b>[2/4]</b> Scheduling missing files for deletion...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[2/4]</b> Scheduling missing files for deletion...</color>");
                    token.ThrowIfCancellationRequested();
                    var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var missingRelPaths = statusDict
                        .Where(x => x.Value.status == "!")
                        .Select(x => MakeRelative(root, x.Key) ?? x.Key)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(NormalizeRelativeTarget)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    await ScheduleMissingForDeletion(root, missingRelPaths, token).ConfigureAwait(false);

                    LogToConsole("<b>[3/4]</b> Checking for new/unversioned files...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[3/4]</b> Checking for new/unversioned files...</color>");

                    token.ThrowIfCancellationRequested();
                    var currentStatus = await SvnRunner.GetFullStatusDictionaryAsync(root).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    var unversionedPaths = currentStatus
                        .Where(x => x.Value.status == "?")
                        .Select(x => MakeRelative(root, x.Key) ?? x.Key)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(NormalizeRelativeTarget)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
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

                    bool addedNewFiles = false;
                    if (unversionedPaths.Count > 0)
                    {
                        LogToConsole($"Found {unversionedPaths.Count} new file(s). Adding to SVN...");
                        SetCommitCurrentFileText($"<color={SVNColors.Info}>Adding {unversionedPaths.Count} new item(s) to SVN...</color>");
                        string addTargetsFile = Path.Combine(Path.GetTempPath(), $"svn_add_{Guid.NewGuid():N}.txt");
                        try
                        {
                            await WriteLinesTempFileAsync(addTargetsFile, unversionedPaths, token).ConfigureAwait(false);
                            await RunPreparationCommandLiveAsync(
                                $"add --parents --targets {QuoteSvnArg(addTargetsFile)}",
                                root,
                                token,
                                "[3/4] Adding to SVN").ConfigureAwait(false);
                            addedNewFiles = true;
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

                    var statusForGuard = addedNewFiles
                        ? await SvnRunner.GetFullStatusDictionaryAsync(root).ConfigureAwait(false)
                        : currentStatus;

                    var candidateTargets = statusForGuard
                        .Where(x => DisplayStatuses.Contains(x.Value.status ?? string.Empty))
                        .Select(x => MakeRelative(root, x.Key) ?? x.Key)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var guardReport = await EvaluatePreCommitGuardsAsync(root, candidateTargets, token).ConfigureAwait(false);
                    LogGuardReport("Commit All", guardReport);
                    if (guardReport.HasHardBlockers)
                        return;

                    LogToConsole("<b>[4/4]</b> Sending to server...");
                    SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[4/4]</b> Sending to server...</color>");
                    Interlocked.Exchange(ref _commitFilesProcessed, 0);
                    Interlocked.Exchange(ref _commitFilesTotal, 0);

                    ShowProgressBar(0.02f);

                    string command = $"commit --no-unlock -F {QuoteSvnArg(msgFile)} --non-interactive .";

                    try
                    {
                        await RunCommitProcessAsync(command, root, token).ConfigureAwait(false);
                        UpdateProgress(1.0f);
                        FinalizeSuccessfulCommit();
                    }
                    catch (OperationCanceledException)
                    {
                        LogToConsole($"<color={SVNColors.Error}><b>[ABORTED]</b> Commit cancelled.</color>");
                        RunPostCancelCleanup(root);
                    }
                    catch (Exception ex)
                    {
                        HideProgressBar();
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
                    if (shouldRefreshAfterExit)
                    {
                        await SafeRefreshStatusAsync().ConfigureAwait(false);
                        await RefreshStatusBarAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                ExitProcessing();
            }
        }

        #endregion

        #region Commit Selected

        private static List<string> InjectMissingParentPaths(HashSet<string> selectedPaths, List<SvnTreeElement> allElements)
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
                string currentParent = string.Empty;

                for (int i = 0; i < parts.Length - 1; i++)
                {
                    currentParent = string.IsNullOrEmpty(currentParent) ? parts[i] : currentParent + "/" + parts[i];

                    if (!resultSet.Contains(currentParent) &&
                        elementDict.TryGetValue(NormalizeForCompare(currentParent), out var parentEl) &&
                        (parentEl.Status == "?" || parentEl.Status == "!" || parentEl.Status == "A"))
                    {
                        result.Add(currentParent);
                        resultSet.Add(currentParent);
                    }
                }
            }

            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task ExecuteCommitSelected(string message)
        {
            if (IsInactive()) return;

            List<SvnTreeElement> snapshot = null;
            try
            {
                var current = svnManager?.GetModule<SVNStatus>()?.GetCurrentData();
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

            await ExecuteCommitSelected(message, snapshot).ConfigureAwait(false);
        }

        public async Task ExecuteCommitSelected(string message, List<SvnTreeElement> selectionSnapshot)
        {
            if (IsInactive()) return;

            message = SanitizeCommitMessage(message);
            if (string.IsNullOrWhiteSpace(message))
            {
                LogToConsole($"<color={SVNColors.Warning}>Error:</color> Commit message is empty!");
                return;
            }

            if (!TryEnterProcessing()) return;

            bool shouldRefreshAfterExit = false;

            try
            {
                string root = NormalizeRoot(svnManager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                    return;
                }

                var statusModule = svnManager?.GetModule<SVNStatus>();
                if (statusModule == null)
                {
                    LogToConsole($"<color={SVNColors.Warning}>Error:</color> SVN Status module not found.");
                    return;
                }

                var allElements = statusModule.GetCurrentData()?.ToList() ?? new List<SvnTreeElement>();

                var localCts = new CancellationTokenSource();
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _commitCTS, localCts));
                CancellationToken token = localCts.Token;

                await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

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

                if (await AbortIfConflictsPresentAsync("Commit Selected", token).ConfigureAwait(false))
                    return;

                selectedItems = selectedItems.Where(e => PreProcessStatuses.Contains(e.Status ?? string.Empty)).ToList();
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

                string msgFile = Path.Combine(Path.GetTempPath(), $"svn_msg_{Guid.NewGuid():N}.txt");

                ClearCommitConsole();
                ResetCommitCounters();
                lock (_stateSync) { _commitRootNormalized = root; }
                SetCommitCurrentFileText($"<color={SVNColors.Header}><b>Preparing Commit Selected...</b></color>");

                try
                {
                    await WriteTextTempFileAsync(msgFile, message, token).ConfigureAwait(false);
                    shouldRefreshAfterExit = true;

                    LogToConsole("<b>Initiating Commit Selected...</b>");

                    bool cleanupOk = await CleanupWorkingCopy(root, token, "<b>[1/4]</b> Cleaning up working copy...").ConfigureAwait(false);
                    if (!cleanupOk) return;

                    var missingRelPaths = selectedItems
                        .Where(e => e.Status == "!")
                        .Select(e => Path.IsPathRooted(e.FullPath) ? MakeRelative(root, e.FullPath) : e.FullPath)
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .ToList();

                    await ScheduleMissingForDeletion(root, missingRelPaths, token, "<b>[2/4]</b> Scheduling missing files for deletion...").ConfigureAwait(false);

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
                            string fullNative = ResolvePhysicalPath(root, leafRel);
                            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            bool insideRoot = !string.IsNullOrWhiteSpace(fullNative) &&
                                              fullNative.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

                            if (insideRoot && Directory.Exists(fullNative))
                            {
                                LogToConsole($"<color={SVNColors.Dim}>Single folder selected ({leafRel}) - expanding to its pending children...</color>");
                                SetCommitCurrentFileText($"<color={SVNColors.Info}>[3/4] Expanding selected folder: {leafRel}</color>");

                                foreach (var el in allElements)
                                {
                                    if (el == null || string.IsNullOrWhiteSpace(el.FullPath)) continue;
                                    if (!PreProcessStatuses.Contains(el.Status ?? string.Empty)) continue;

                                    string elRel = NormalizeRelativeTarget(Path.IsPathRooted(el.FullPath) ? MakeRelative(root, el.FullPath) : el.FullPath);
                                    if (string.IsNullOrWhiteSpace(elRel)) continue;

                                    if (elRel.StartsWith(leafRel + "/", StringComparison.OrdinalIgnoreCase) &&
                                        expandedLeafPaths.Add(elRel) &&
                                        !selectedByPath.ContainsKey(elRel))
                                    {
                                        selectedByPath[elRel] = el;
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
                                        token.ThrowIfCancellationRequested();
                                        var freshStatus = await SvnRunner.GetFullStatusDictionaryAsync(root).ConfigureAwait(false);
                                        token.ThrowIfCancellationRequested();
                                        bool hasConflict = false;
                                        var freshChildren = new List<(string norm, string status)>();

                                        foreach (var kv in freshStatus)
                                        {
                                            string rel = MakeRelative(root, kv.Key);
                                            if (string.IsNullOrWhiteSpace(rel)) continue;
                                            string norm = NormalizeRelativeTarget(rel);
                                            if (string.IsNullOrWhiteSpace(norm)) continue;
                                            if (!norm.StartsWith(leafRel + "/", StringComparison.OrdinalIgnoreCase)) continue;

                                            string st = kv.Value.status ?? string.Empty;
                                            if (st.IndexOf('C') >= 0) { hasConflict = true; continue; }
                                            if (!PreProcessStatuses.Contains(st)) continue;

                                            freshChildren.Add((norm, st));
                                        }

                                        if (hasConflict)
                                        {
                                            LogToConsole($"<color={SVNColors.Error}><b>COMMIT BLOCKED</b> - folder '{leafRel}' contains unresolved conflict(s).</color>");
                                            LogToConsole($"<color={SVNColors.Warning}>Resolve them first, then retry.</color>");
                                            PostToMainThreadSafe(() => { try { svnManager?.PanelHandler?.Button_OpenResolve(); } catch { } });
                                            return;
                                        }

                                        foreach (var (norm, st) in freshChildren)
                                        {
                                            if (expandedLeafPaths.Add(norm) && !selectedByPath.ContainsKey(norm))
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
                                    catch (OperationCanceledException) { throw; }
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
                        long nowTick = CommitClock.ElapsedMilliseconds;
                        if (nowTick - lastTargetUiTick >= CommitUiThrottleMs || checkedTargetCount == finalTargets.Count)
                        {
                            lastTargetUiTick = nowTick;
                            SetCommitCurrentFileText(
                                $"<color={SVNColors.Info}>[3/4] Checking [{checkedTargetCount}/{finalTargets.Count}]: {t}</color>");
                            await Task.Yield();
                            token.ThrowIfCancellationRequested();
                        }

                        string fullNative = ResolvePhysicalPath(root, t);
                        bool exists = !string.IsNullOrWhiteSpace(fullNative) && (File.Exists(fullNative) || Directory.Exists(fullNative));

                        selectedByPath.TryGetValue(t, out var match);
                        bool isDelete = match != null && deleteStatuses.Contains(match.Status);

                        if (exists || isDelete)
                            actualTargets.Add(t);
                        else
                            missingOnDisk.Add(t);
                    }

                    if (missingOnDisk.Count > 0)
                        LogToConsole($"<color={SVNColors.Warning}>Warning: {missingOnDisk.Count} selected path(s) missing on disk - skipped.</color>");

                    if (actualTargets.Count == 0)
                    {
                        LogToConsole($"<color={SVNColors.Warning}>No existing targets left to commit.</color>");
                        return;
                    }

                    var guardReport = await EvaluatePreCommitGuardsAsync(root, actualTargets, token).ConfigureAwait(false);
                    LogGuardReport("Commit Selected", guardReport);
                    if (guardReport.HasHardBlockers)
                        return;

                    var fileTargets = new List<string>(actualTargets.Count);
                    var dirTargets = new List<string>(actualTargets.Count);
                    foreach (var t in actualTargets)
                    {
                        string fullNative = ResolvePhysicalPath(root, t);
                        if (!string.IsNullOrWhiteSpace(fullNative) && Directory.Exists(fullNative))
                            dirTargets.Add(t);
                        else
                            fileTargets.Add(t);
                    }

                    string dirsPart = dirTargets.Count > 0 ? $" + {dirTargets.Count} folder(s) [structure]" : string.Empty;
                    LogToConsole($"<color={SVNColors.Header}>Commit targets: {fileTargets.Count} file(s){dirsPart} = {actualTargets.Count} total</color>");
                    SetCommitCurrentFileText($"<color={SVNColors.Info}>[3/4] Prepared {actualTargets.Count} commit target(s).</color>");

                    string addTargetsFile = Path.Combine(Path.GetTempPath(), $"svn_commit_add_{Guid.NewGuid():N}.txt");
                    try
                    {
                        var ignoreModule = svnManager?.GetModule<SVNIgnore>();

                        var toAdd = actualTargets
                            .Where(t => selectedByPath.TryGetValue(t, out var el) && el.Status == "?")
                            .Where(t =>
                            {
                                string fullNative = ResolvePhysicalPath(root, t);
                                return !string.IsNullOrWhiteSpace(fullNative) && (File.Exists(fullNative) || Directory.Exists(fullNative));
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
                            await WriteLinesTempFileAsync(addTargetsFile, toAdd, token).ConfigureAwait(false);
                            await RunPreparationCommandLiveAsync(
                                $"add --parents --targets {QuoteSvnArg(addTargetsFile)}",
                                root,
                                token,
                                "[3/4] Adding to SVN").ConfigureAwait(false);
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
                        await CommitTargetsLiveAsync(root, actualTargets, msgFile, token, actualTargets.Count).ConfigureAwait(false);
                        UpdateProgress(1.0f);
                        FinalizeSuccessfulCommit();
                    }
                    catch (OperationCanceledException)
                    {
                        LogToConsole($"<color={SVNColors.Error}><b>[ABORTED]</b> Commit cancelled.</color>");
                        RunPostCancelCleanup(root);
                    }
                    catch (Exception ex)
                    {
                        HideProgressBar();
                        if (ex.Message.Contains("E160037"))
                        {
                            LogToConsole($"<color={SVNColors.Error}><b>[LOCK ERROR]</b> SVN cannot verify a lock on a committed file (E160037).</color>");
                            LogToConsole($"<color={SVNColors.Warning}>Open the Lock panel, release or steal the lock, then retry.</color>");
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
                    if (shouldRefreshAfterExit)
                    {
                        await SafeRefreshStatusAsync().ConfigureAwait(false);
                        await RefreshStatusBarAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                ExitProcessing();
            }
        }

        private void RunPostCancelCleanup(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || IsInactive()) return;

            var commitCts = Volatile.Read(ref _commitCTS);
            CancellationToken cancelToken = commitCts != null ? commitCts.Token : CancellationToken.None;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
                    if (IsInactive()) return;

                    // Do not run cleanup if a new commit operation has already started.
                    if (Volatile.Read(ref _processingFlag) != 0)
                        return;

                    const int maxAttempts = 2;
                    for (int attempt = 1; attempt <= maxAttempts; attempt++)
                    {
                        if (IsInactive() || Volatile.Read(ref _processingFlag) != 0)
                            return;

                        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        try
                        {
                            await SvnRunner.RunAsync("cleanup", root, true, timeoutCts.Token).ConfigureAwait(false);
                            LogToConsole($"<color={SVNColors.Success}><b>[ABORTED]</b> Working copy cleaned up - ready for retry.</color>");
                            return;
                        }
                        catch (OperationCanceledException) when (attempt < maxAttempts)
                        {
                            await Task.Delay(600, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (attempt < maxAttempts &&
                                                   (ex.Message.IndexOf("locked", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                    ex.Message.IndexOf("busy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                    ex.Message.IndexOf("E155004", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            await Task.Delay(600, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogErrorToOutput($"[Commit] Post-cancel cleanup failed: {ex.Message}");
                }
            }, cancelToken);
        }

        private static async Task WriteTextTempFileAsync(string path, string content, CancellationToken token)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await Task.Run(() =>
                    {
                        using var fs = new FileStream(
                            path,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.Read);
                        using var writer = new StreamWriter(fs, new UTF8Encoding(false));
                        writer.Write(content);
                    }, token).ConfigureAwait(false);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    await Task.Delay(120 * attempt, token).ConfigureAwait(false);
                }
            }
        }

        private static async Task WriteLinesTempFileAsync(string path, IEnumerable<string> lines, CancellationToken token)
        {
            const int maxAttempts = 3;
            var snapshot = lines as IList<string> ?? lines.ToList();

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    await Task.Run(() =>
                    {
                        using var fs = new FileStream(
                            path,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.Read);
                        using var writer = new StreamWriter(fs, new UTF8Encoding(false));
                        for (int i = 0; i < snapshot.Count; i++)
                            writer.WriteLine(snapshot[i]);
                    }, token).ConfigureAwait(false);
                    return;
                }
                catch (IOException) when (attempt < maxAttempts)
                {
                    await Task.Delay(120 * attempt, token).ConfigureAwait(false);
                }
            }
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
            try
            {
                await Task.Run(() => File.WriteAllLines(targetsFile, filteredDeletions, new UTF8Encoding(false)), token).ConfigureAwait(false);

                await RunPreparationCommandLiveAsync(
                    $"delete --force --targets {QuoteSvnArg(targetsFile)}",
                    root,
                    token,
                    "[2/4] Scheduling deletion").ConfigureAwait(false);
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
                if (string.IsNullOrWhiteSpace(line) || IsInactive())
                    return;

                string[] segments = line.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                foreach (string segment in segments)
                {
                    string entry = segment.Trim();
                    if (string.IsNullOrWhiteSpace(entry)) continue;

                    if (entry.StartsWith("[SVN ERROR]", StringComparison.OrdinalIgnoreCase))
                        entry = entry.Substring("[SVN ERROR]".Length).Trim();

                    int separator = entry.IndexOfAny(new[] { ' ', '\t' });
                    if (separator <= 0 || separator >= entry.Length - 1) continue;

                    string action = entry.Substring(0, separator).Trim();
                    if (!string.Equals(action, "A", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action, "D", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action, "Adding", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action, "Deleting", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string path = entry.Substring(separator + 1).Trim();
                    if (string.IsNullOrWhiteSpace(path)) continue;

                    long nowMs = CommitClock.ElapsedMilliseconds;
                    long lastMs = Interlocked.Read(ref _lastPreparationUiTick);
                    if (nowMs - lastMs < CommitUiThrottleMs)
                        continue;

                    if (Interlocked.CompareExchange(ref _lastPreparationUiTick, nowMs, lastMs) != lastMs)
                        continue;

                    SetCommitCurrentFileText($"<color={SVNColors.Info}>{stageLabel}: {path}</color>");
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

            lock (_stateSync)
            {
                if (string.IsNullOrWhiteSpace(_commitRootNormalized))
                    _commitRootNormalized = NormalizeRoot(root);
            }

            Interlocked.Exchange(ref _commitFilesProcessed, 0);
            Interlocked.Exchange(ref _commitFilesTotal, fileCount);

            LogToConsole($"<b>[4/4]</b> Sending {list.Count} target(s) to server...");
            SetCommitCurrentFileText($"<color={SVNColors.Header}><b>[4/4]</b> Sending {list.Count} target(s) to server...</color>");

            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_targets_{Guid.NewGuid():N}.txt");
            await Task.Run(() => File.WriteAllLines(targetsFile, list, new UTF8Encoding(false)), token).ConfigureAwait(false);

            try
            {
                string command = $"commit --depth empty --no-unlock --targets {QuoteSvnArg(targetsFile)} -F {QuoteSvnArg(msgFilePath)} --non-interactive";
                SetCommitCurrentFileText($"<color={SVNColors.Info}>[4/4] Waiting for SVN commit response...</color>");
                return await RunCommitProcessAsync(command, root, token).ConfigureAwait(false);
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
                if (string.IsNullOrWhiteSpace(line) || IsInactive()) return;

                var match = CommittedRevisionRegex.Match(line);
                if (match.Success)
                    committedRevision = match.Groups[1].Value;

                ProcessCommitLiveLine(line);
            }, token).ConfigureAwait(false);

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
                ProcessSingleCommitLine(segments[i]);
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
                    if (decorative.IndexOf(line[i]) >= 0) decCount++;
                if ((double)decCount / line.Length > 0.75) return;
            }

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

                long size = 0;
                try
                {
                    string root;
                    lock (_stateSync) { root = _commitRootNormalized; }
                    if (string.IsNullOrWhiteSpace(root))
                        root = NormalizeRoot(svnManager?.WorkingDir);

                    string native = ResolvePhysicalPath(root, filePath);
                    if (!string.IsNullOrWhiteSpace(native) && File.Exists(native))
                    {
                        try { size = new FileInfo(native).Length; } catch { }
                    }
                }
                catch { }

                lock (_sendingFileSizes)
                {
                    _sendingFileSizes.Add(size);
                    _sendingFilePaths.Add(filePath);
                    _sendingTotalBytes += size;
                    _sendingPrefixSums.Add(_sendingTotalBytes);
                    _sendingLetters.Add(actionLetter[0]);
                }

                lock (_stateSync)
                {
                    _lastSendingFilePath = filePath;
                    _lastSendingLetter = actionLetter;
                    _lastSendingCount = current;
                    _lastSendingTotal = total;
                }

                float targetProgress = total > 0
                    ? 0.02f + Math.Min(1f, (float)current / total) * (ProgressSendingPhaseMax - 0.02f)
                    : 0.02f + ((float)current / (current + 50f)) * (ProgressSendingPhaseMax - 0.02f);

                int progressPct = (int)(targetProgress * 100);
                if (progressPct != Volatile.Read(ref _lastCommitProgressPercent))
                {
                    Interlocked.Exchange(ref _lastCommitProgressPercent, progressPct);
                    UpdateProgress(targetProgress);
                }

                long nowMs = CommitClock.ElapsedMilliseconds;
                long lastUiMs = Interlocked.Read(ref _lastCommitUiTick);
                bool shouldUpdateUi = (nowMs - lastUiMs >= CommitUiThrottleMs) || (total > 0 && current >= total);
                if (shouldUpdateUi &&
                    ((total > 0 && current >= total) ||
                     Interlocked.CompareExchange(ref _lastCommitUiTick, nowMs, lastUiMs) == lastUiMs))
                {
                    string capturedPath = filePath;
                    string capturedLetter = actionLetter;
                    int capturedCount = current;
                    int capturedTotal = total;
                    string capturedStats = BuildLiveStatsLine();
                    string letterHex = SVNColors.GetActionLetterHex(actionLetter);

                    PostToMainThreadSafe(() =>
                    {
                        if (svnUI?.CommitCurrentFileText == null) return;

                        string counterPart = capturedTotal > 0 ? $"[{capturedCount}/{capturedTotal}]" : $"[{capturedCount}]";
                        string statsPart = string.IsNullOrEmpty(capturedStats) ? string.Empty : $" | {capturedStats}";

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
                    if (dotsPart[i] == '.') dots++;

                if (dots == 0) return;

                int totalDots;
                long bytesSent = 0;
                long bytesTotal = 0;
                int sendingCount = 0;
                string currentFile = null;
                string currentLetter = null;
                int currentIndex = 0;

                lock (_sendingFileSizes)
                {
                    if (dots == _lastTransmittingDots) return;
                    _lastTransmittingDots = dots;
                    Interlocked.Exchange(ref _transmittingDotsCount, dots);
                    totalDots = dots;

                    sendingCount = _sendingFileSizes.Count;
                    bytesTotal = _sendingTotalBytes;

                    if (totalDots > 0 && totalDots <= sendingCount && _sendingPrefixSums.Count == sendingCount)
                        bytesSent = _sendingPrefixSums[totalDots - 1];
                    else if (totalDots > 0 && totalDots <= sendingCount)
                        for (int i = 0; i < totalDots; i++) bytesSent += _sendingFileSizes[i];
                    else
                        bytesSent = bytesTotal;

                    if (_sendingFilePaths.Count > 0 && totalDots > 0)
                    {
                        int fileIndex = Math.Min(totalDots - 1, _sendingFilePaths.Count - 1);
                        currentFile = _sendingFilePaths[fileIndex];
                        currentIndex = fileIndex + 1;
                        currentLetter = fileIndex < _sendingLetters.Count ? _sendingLetters[fileIndex].ToString() : "M";
                    }
                }

                float transmittingFraction = bytesTotal > 0 ? Math.Min(1f, (float)bytesSent / bytesTotal) : 0f;
                float progress = ProgressSendingPhaseMax + transmittingFraction * (ProgressTransmittingPhase - ProgressSendingPhaseMax);
                int progressPct = (int)(progress * 100);
                if (progressPct != Volatile.Read(ref _lastTransmittingProgressPct))
                {
                    Interlocked.Exchange(ref _lastTransmittingProgressPct, progressPct);
                    UpdateProgress(progress);
                }

                long nowMs = CommitClock.ElapsedMilliseconds;
                long lastTxMs = Interlocked.Read(ref _lastTransmittingUiTick);
                bool isFinal = sendingCount > 0 && totalDots >= sendingCount;
                if (!isFinal)
                {
                    if (nowMs - lastTxMs < 150) return;
                    if (Interlocked.CompareExchange(ref _lastTransmittingUiTick, nowMs, lastTxMs) != lastTxMs)
                        return;
                }
                else
                {
                    Interlocked.Exchange(ref _lastTransmittingUiTick, nowMs);
                }

                int percent = bytesTotal > 0 ? (int)(bytesSent * 100 / bytesTotal) : 0;
                string bytesPart = bytesTotal > 0
                    ? $"{FormatBytes(bytesSent)} / {FormatBytes(bytesTotal)} ({percent}%)"
                    : $"{totalDots} transmitted";

                int capturedTotal;
                lock (_stateSync) { capturedTotal = _lastSendingTotal; }

                string capturedFile = currentFile;
                string capturedLetter = currentLetter;
                int capturedIndex = currentIndex;
                string capturedBytes = bytesPart;
                string capturedStats = BuildLiveStatsLine();

                PostToMainThreadSafe(() =>
                {
                    if (svnUI?.CommitCurrentFileText == null) return;

                    if (!string.IsNullOrEmpty(capturedFile))
                    {
                        string counterPart = capturedTotal > 0 ? $"[{capturedIndex}/{capturedTotal}]" : $"[{capturedIndex}]";
                        string statsPart = string.IsNullOrEmpty(capturedStats) ? string.Empty : $" | {capturedStats}";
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

                string lastFile, lastLetter;
                int lastTotal, lastCount;
                lock (_stateSync)
                {
                    lastFile = _lastSendingFilePath;
                    lastLetter = _lastSendingLetter;
                    lastTotal = _lastSendingTotal;
                    lastCount = _lastSendingCount;
                }

                string stats = BuildLiveStatsLine();
                string letterHex = SVNColors.GetActionLetterHex(lastLetter);

                PostToMainThreadSafe(() =>
                {
                    if (svnUI?.CommitCurrentFileText == null) return;

                    if (!string.IsNullOrEmpty(lastFile))
                    {
                        string counterPart = lastTotal > 0 ? $"[{lastCount}/{lastTotal}]" : $"[{lastCount}]";
                        string statsPart = string.IsNullOrEmpty(stats) ? string.Empty : $" | {stats}";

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

                string stats = BuildLiveStatsLine();
                if (totalProcessed > 0)
                    LogToConsole($"<color={SVNColors.Success}>Files committed: <b>{totalProcessed}</b> - </color>{stats}");

                PostToMainThreadSafe(() =>
                {
                    if (svnUI?.CommitCurrentFileText == null) return;
                    string statsPart = string.IsNullOrEmpty(stats) ? string.Empty : $" | {stats}";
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
            _transmittingPhaseLogged = 0;
            Interlocked.Exchange(ref _transmittingDotsCount, 0);
            Interlocked.Exchange(ref _commitFilesProcessed, 0);
            Interlocked.Exchange(ref _commitFilesTotal, 0);
            Interlocked.Exchange(ref _commitAddedCount, 0);
            Interlocked.Exchange(ref _commitDeletedCount, 0);
            Interlocked.Exchange(ref _commitUpdatedCount, 0);
            Interlocked.Exchange(ref _commitReplacedCount, 0);
            Interlocked.Exchange(ref _lastCommitUiTick, 0);
            Interlocked.Exchange(ref _lastPreparationUiTick, 0);
            Interlocked.Exchange(ref _lastCommitProgressPercent, -1);
            Interlocked.Exchange(ref _lastTransmittingUiTick, 0);
            Interlocked.Exchange(ref _lastTransmittingProgressPct, -1);

            lock (_statsCacheLock)
            {
                _cachedStatsA = -1;
                _cachedStatsM = -1;
                _cachedStatsD = -1;
                _cachedStatsR = -1;
                _cachedLiveStatsLine = string.Empty;
            }

            lock (_sendingFileSizes)
            {
                _sendingFileSizes.Clear();
                _sendingFilePaths.Clear();
                _sendingPrefixSums.Clear();
                _sendingLetters.Clear();
                _sendingTotalBytes = 0;
                _lastTransmittingDots = 0;
            }

            lock (_stateSync)
            {
                _lastSendingFilePath = null;
                _lastSendingLetter = null;
                _lastSendingCount = 0;
                _lastSendingTotal = 0;
                _commitRootNormalized = null;
            }
        }

        private string BuildLiveStatsLine()
        {
            int a = Volatile.Read(ref _commitAddedCount);
            int m = Volatile.Read(ref _commitUpdatedCount);
            int d = Volatile.Read(ref _commitDeletedCount);
            int r = Volatile.Read(ref _commitReplacedCount);

            lock (_statsCacheLock)
            {
                if (a == _cachedStatsA &&
                    m == _cachedStatsM &&
                    d == _cachedStatsD &&
                    r == _cachedStatsR)
                {
                    return _cachedLiveStatsLine;
                }

                var sb = new StringBuilder(96);
                if (a > 0) sb.Append($"<color={SVNColors.StatusAdded}>A:{a}</color>");
                if (m > 0)
                {
                    if (sb.Length > 0) sb.Append("  ");
                    sb.Append($"<color={SVNColors.StatusModified}>M:{m}</color>");
                }
                if (d > 0)
                {
                    if (sb.Length > 0) sb.Append("  ");
                    sb.Append($"<color={SVNColors.StatusDeleted}>D:{d}</color>");
                }
                if (r > 0)
                {
                    if (sb.Length > 0) sb.Append("  ");
                    sb.Append($"<color={SVNColors.StatusReplaced}>R:{r}</color>");
                }

                _cachedStatsA = a;
                _cachedStatsM = m;
                _cachedStatsD = d;
                _cachedStatsR = r;
                _cachedLiveStatsLine = sb.ToString();

                return _cachedLiveStatsLine;
            }
        }

        #endregion

        #region UI

        private void ClearCommitConsole() => PostToMainThreadSafe(() =>
        {
            if (svnUI?.CommitConsoleContent != null)
                svnUI.CommitConsoleContent.text = string.Empty;
        });

        private void ShowProgressBar(float initialValue) => PostToMainThreadSafe(() =>
        {
            if (svnUI?.OperationProgressBar == null) return;
            svnUI.OperationProgressBar.gameObject.SetActive(true);
            svnUI.OperationProgressBar.value = Mathf.Clamp01(initialValue);
        });

        private void UpdateProgress(float value) => PostToMainThreadSafe(() =>
        {
            if (svnUI?.OperationProgressBar != null)
                svnUI.OperationProgressBar.value = Mathf.Clamp01(value);
        });

        private void HideProgressBar() => PostToMainThreadSafe(() =>
        {
            if (svnUI?.OperationProgressBar != null)
            {
                svnUI.OperationProgressBar.value = 0f;
                svnUI.OperationProgressBar.gameObject.SetActive(false);
            }
        });

        private void SetCommitCurrentFileText(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            PostToMainThreadSafe(() =>
            {
                if (svnUI?.CommitCurrentFileText != null)
                    svnUI.CommitCurrentFileText.text = message;
            });
        }

        private void LogToConsole(string msg)
        {
            string normalized = msg?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(normalized)) return;

            PostToMainThreadSafe(() =>
            {
                if (svnUI?.CommitConsoleContent != null)
                    SVNLogBridge.UpdateUIField(svnUI.CommitConsoleContent, normalized + "\n", append: true);
            });
        }

        #endregion

        #region Status Refresh / Cleanup

        private async Task<bool> CleanupWorkingCopy(string root, CancellationToken token, string stepLog = null)
        {
            string displayStep = !string.IsNullOrEmpty(stepLog)
                ? stepLog
                : "<b>[1/4]</b> Cleaning up database...";

            LogToConsole(displayStep);
            SetCommitCurrentFileText(displayStep);

            try
            {
                await SvnRunner.RunAsync("cleanup", root, false, token).ConfigureAwait(false);
                LogToConsole($"<color={SVNColors.Success}>Cleanup complete</color>");
                SetCommitCurrentFileText($"<color={SVNColors.Success}>[1/4] Cleanup complete.</color>");
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogToConsole($"<color={SVNColors.Warning}><b>[Warning]</b> Cleanup failed ({ex.Message}) - proceeding with commit anyway.</color>");
                return true;
            }
        }

        private async Task RefreshStatusBarAsync()
        {
            if (IsInactive() || SVNLogBridge.IsShuttingDown || svnManager == null)
                return;

            string root = NormalizeRoot(svnManager.WorkingDir);
            if (string.IsNullOrWhiteSpace(root))
                return;

            var bar = svnManager.GetModule<SVNBar>();
            if (bar == null)
                return;

            try
            {
                await bar.RefreshNowAsync(forceRemoteCheck: true, isRefreshing: false).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogWarning($"[Commit] Status bar refresh failed: {ex.Message}");
            }
        }

        private void FinalizeSuccessfulCommit()
        {
            SVNStatus.ClearLockCache();
            svnManager?.GetModule<SVNStatus>()?.ClearTreeAndCache();

            if (svnManager != null)
                svnManager.DiskChangesDetected = true;

            PostToMainThreadSafe(() =>
            {
                if (svnUI?.CommitMessageInput != null)
                    svnUI.CommitMessageInput.text = string.Empty;
            });
        }

        private async Task SafeRefreshStatusAsync()
        {
            if (IsInactive() || SVNLogBridge.IsShuttingDown || svnManager == null || string.IsNullOrWhiteSpace(svnManager.WorkingDir))
                return;

            try
            {
                var statusModule = svnManager.GetModule<SVNStatus>();
                if (statusModule == null)
                {
                    try { await svnManager.RefreshStatus().ConfigureAwait(false); } catch { }
                    return;
                }

                statusModule.ClearTreeAndCache();

                PostToMainThreadSafe(() =>
                {
                    try
                    {
                        if (svnUI?.TreeDisplay != null)
                            SVNLogBridge.UpdateUIField(svnUI.TreeDisplay, string.Empty, "TREE", append: false);
                        if (svnUI?.CommitTreeDisplay != null)
                            SVNLogBridge.UpdateUIField(svnUI.CommitTreeDisplay, string.Empty, "COMMIT_TREE", append: false);
                    }
                    catch { }
                });

                try
                {
                    await statusModule.ExecuteRefreshWithAutoExpand().ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (!IsInactive() && !SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogError($"[Commit] ExecuteRefreshWithAutoExpand failed: {ex.Message} - fallback to RefreshStatus");
                    try { await svnManager.RefreshStatus().ConfigureAwait(false); } catch { }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsInactive() && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[Commit] Background refresh failed: {ex.Message}");
            }
        }

        #endregion

        #region Utility

        private static string NormalizeRoot(string root) =>
            string.IsNullOrWhiteSpace(root) ? string.Empty : root.Replace('\\', '/').TrimEnd('/');

        private static string NormalizeRelativeTarget(string path) =>
            string.IsNullOrWhiteSpace(path) ? null : path.Replace('\\', '/').Trim().Trim('/');

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        #endregion

        private void LogGuardReport(string operationName, PreCommitGuardReport report)
        {
            if (report == null) return;

            if (report.HasHardBlockers)
            {
                var sb = new StringBuilder(report.HardBlockers.Count * 64 + 256);
                sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
                sb.AppendLine($"<color={SVNColors.Error}><b>  {operationName.ToUpperInvariant()} BLOCKED ({report.HardBlockers.Count} BLOCKER(S))</b></color>");
                sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
                foreach (var b in report.HardBlockers.Take(25))
                    sb.AppendLine($"  <color={SVNColors.Error}>- {b}</color>");
                if (report.HardBlockers.Count > 25)
                    sb.AppendLine($"  <color={SVNColors.Dim}>... and {report.HardBlockers.Count - 25} more</color>");
                sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
                LogToConsole(sb.ToString());
            }

            if (report.Warnings.Count > 0)
            {
                var sb = new StringBuilder(report.Warnings.Count * 64 + 128);
                sb.AppendLine($"<color={SVNColors.Warning}><b>[Pre-Commit Guard] {report.Warnings.Count} warning(s):</b></color>");
                foreach (var w in report.Warnings.Take(20))
                    sb.AppendLine($"  <color={SVNColors.Warning}>- {w}</color>");
                if (report.Warnings.Count > 20)
                    sb.AppendLine($"  <color={SVNColors.Dim}>... and {report.Warnings.Count - 20} more</color>");
                LogToConsole(sb.ToString());
            }
        }

        private async Task<PreCommitGuardReport> EvaluatePreCommitGuardsAsync(
    string root,
    IEnumerable<string> targetRelPaths,
    CancellationToken token)
        {
            var report = new PreCommitGuardReport();
            var targets = (targetRelPaths ?? Array.Empty<string>())
                .Select(p => NormalizeRelativeTarget(Path.IsPathRooted(p) ? MakeRelative(root, p) : p))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (targets.Count == 0)
                return report;

            var statusDict = svnManager?.CurrentStatusDict;
            var normalizedStatus = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (statusDict != null)
            {
                foreach (var kv in statusDict)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    string relKey = NormalizeRelativeTarget(Path.IsPathRooted(kv.Key) ? MakeRelative(root, kv.Key) : kv.Key);
                    if (string.IsNullOrWhiteSpace(relKey)) continue;

                    string existing = normalizedStatus.TryGetValue(relKey, out var prev) ? prev : string.Empty;
                    string current = kv.Value.status ?? string.Empty;
                    normalizedStatus[relKey] = existing + current;
                }

                foreach (var t in targets)
                {
                    token.ThrowIfCancellationRequested();
                    if (!normalizedStatus.TryGetValue(t, out var st)) continue;
                    if (st.IndexOf('C') >= 0)
                        report.HardBlockers.Add($"[C] Conflict: {t}");
                    else if (st.IndexOf('~') >= 0)
                        report.HardBlockers.Add($"[~] Obstructed: {t}");
                }
            }

            string me = (svnManager?.CurrentUserName ?? string.Empty).Trim();
            var lockCache = svnManager?.LockCache;
            var locks = lockCache?.Locks;
            var lockModule = svnManager?.GetModule<SVNLock>();

            if ((locks == null || lockCache?.IsValid() != true) && lockModule != null)
            {
                try
                {
                    using var guardCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    guardCts.CancelAfter(TimeSpan.FromSeconds(10));
                    var res = await lockModule.RefreshLockCacheAsync(force: false, token: guardCts.Token).ConfigureAwait(false);
                    if (res.Succeeded)
                        locks = svnManager?.LockCache?.Locks;
                    else
                        report.Warnings.Add("Could not verify server locks (cache stale/offline).");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    report.Warnings.Add("Lock check timed out — proceeding with caution.");
                }
            }

            var normalizedLocks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (locks != null)
            {
                foreach (var kv in locks)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    string relKey = NormalizeRelativeTarget(Path.IsPathRooted(kv.Key) ? MakeRelative(root, kv.Key) : kv.Key);
                    if (string.IsNullOrWhiteSpace(relKey)) continue;
                    string owner = (kv.Value?.Owner ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(owner))
                        normalizedLocks[relKey] = owner;
                }
            }

            HashSet<string> protectedSet = null;
            if (svnManager?.GetModule<SVNFileProtection>() != null)
            {
                try
                {
                    var rawProt = await SvnRunner.GetProtectedPathsAsync(root, token).ConfigureAwait(false);
                    if (rawProt != null)
                    {
                        protectedSet = new HashSet<string>(
                            rawProt
                                .Select(p => NormalizeRelativeTarget(Path.IsPathRooted(p) ? MakeRelative(root, p) : p))
                                .Where(p => !string.IsNullOrWhiteSpace(p)),
                            StringComparer.OrdinalIgnoreCase);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            foreach (var t in targets)
            {
                token.ThrowIfCancellationRequested();

                normalizedLocks.TryGetValue(t, out var owner);
                owner = (owner ?? string.Empty).Trim();

                bool hasOwner = !string.IsNullOrEmpty(owner);
                bool isMine = hasOwner && !string.IsNullOrEmpty(me) &&
                              owner.Equals(me, StringComparison.OrdinalIgnoreCase);

                if (hasOwner && !isMine)
                    report.HardBlockers.Add($"[LOCKED BY {owner}] {t}");
                else if (protectedSet != null && protectedSet.Contains(t) && !isMine)
                    report.Warnings.Add($"[needs-lock without your lock] {t}");
            }

            return report;
        }

        private sealed class PreCommitGuardReport
        {
            public readonly List<string> HardBlockers = new();
            public readonly List<string> Warnings = new();
            public bool HasHardBlockers => HardBlockers.Count > 0;
        }

    }
}
