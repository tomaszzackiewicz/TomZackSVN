using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public sealed class SVNCommitAllOperation
    {
        private const string CommitStatuses = "MADR";

        private readonly SVNCommitContext _ctx;

        public SVNCommitAllOperation(SVNCommitContext ctx)
        {
            _ctx = ctx;
        }

        public async void ExecuteEntry()
        {
            if (_ctx == null || _ctx.IsInactive() || _ctx.IsProcessing())
                return;

            // TMP_InputField czytamy tutaj, czyli na watku wywolujacym UI,
            // a nie dopiero po pierwszym await.
            string rawMessage = ReadCommitMessage();

            try
            {
                await ExecuteAsync(rawMessage).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Commit] CommitAll failed: {ex.Message}");
            }
        }

        public Task ExecuteAsync()
        {
            return ExecuteAsync(ReadCommitMessage());
        }

        private async Task ExecuteAsync(string rawMessage)
        {
            if (_ctx == null || _ctx.IsInactive())
                return;

            if (_ctx.TryEnterProcessing == null ||
                _ctx.Preparation == null ||
                _ctx.Guard == null ||
                _ctx.Conflicts == null ||
                _ctx.UiHelper == null ||
                _ctx.LiveOutput == null)
            {
                SVNLogBridge.LogError("[Commit] Commit context is incomplete.");
                return;
            }

            if (!_ctx.TryEnterProcessing())
                return;

            bool shouldRefreshAfterExit = false;
            bool ctsCleared = false;
            CancellationTokenSource localCts = null;
            string msgFile = null;
            string root = null;

            try
            {
                string message = SanitizeCommitMessage(rawMessage);
                if (string.IsNullOrWhiteSpace(message))
                {
                    _ctx.Log($"<color={SVNColors.Warning}>Error:</color> Commit message is empty!");
                    return;
                }

                root = NormalizeRoot(_ctx.Manager?.WorkingDir);
                if (string.IsNullOrWhiteSpace(root))
                {
                    _ctx.Log($"<color={SVNColors.Warning}>Error:</color> Working directory is not set.");
                    return;
                }

                localCts = new CancellationTokenSource();
                CancellationToken token = _ctx.ReplaceCts != null
                    ? _ctx.ReplaceCts(localCts)
                    : localCts.Token;

                await _ctx.Manager.CancelBackgroundTasksAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (await _ctx.Conflicts
                        .AbortIfConflictsPresentAsync("Commit All", token)
                        .ConfigureAwait(false))
                {
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Error}>Commit blocked by unresolved conflict(s).</color>");
                    return;
                }

                if (!EnsureRootStillCurrent(root))
                    return;

                msgFile = Path.Combine(
                    Path.GetTempPath(),
                    $"svn_msg_{Guid.NewGuid():N}.txt");

                try
                {
                    _ctx.UiHelper.ClearCommitConsole();
                    _ctx.LiveOutput.Reset();
                    _ctx.LiveOutput.SetRoot(root);
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>Preparing Commit All...</b></color>");

                    shouldRefreshAfterExit = true;

                    await _ctx.Preparation
                        .WriteTextTempFileAsync(msgFile, message, token)
                        .ConfigureAwait(false);

                    _ctx.Log("<b>Initiating Commit All...</b>");

                    bool cleanupOk = await _ctx.Preparation
                        .CleanupWorkingCopy(
                            root,
                            token,
                            "<b>[1/4]</b> Cleaning up working copy...")
                        .ConfigureAwait(false);

                    if (!cleanupOk)
                        return;

                    // ---------------------------------------------------------
                    // [2/4] Missing -> scheduled deletion
                    // ---------------------------------------------------------
                    _ctx.Log("<b>[2/4]</b> Scheduling missing files for deletion...");
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>[2/4]</b> Scheduling missing files for deletion...</color>");

                    token.ThrowIfCancellationRequested();

                    var statusDict = await SvnRunner
                        .GetFullStatusDictionaryAsync(root, true, token)
                        .ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();

                    var normalizedStatus = BuildNormalizedStatusMap(
                        statusDict,
                        root,
                        out var orderedStatusPaths,
                        out int invalidStatusPathCount);

                    LogInvalidStatusPaths(invalidStatusPathCount, "missing check");

                    var missingRelPaths = ExtractExactStatusPaths(
                        orderedStatusPaths,
                        normalizedStatus,
                        "!");

                    if (missingRelPaths.Count > 0 && !EnsureRootStillCurrent(root))
                        return;

                    await _ctx.Preparation
                        .ScheduleMissingForDeletion(root, missingRelPaths, token)
                        .ConfigureAwait(false);

                    // ---------------------------------------------------------
                    // [3/4] Unversioned -> add
                    // ---------------------------------------------------------
                    _ctx.Log("<b>[3/4]</b> Checking for new/unversioned files...");
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>[3/4]</b> Checking for new/unversioned files...</color>");

                    token.ThrowIfCancellationRequested();

                    var currentStatus = await SvnRunner
                        .GetFullStatusDictionaryAsync(root, true, token)
                        .ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();

                    var normalizedCurrentStatus = BuildNormalizedStatusMap(
                        currentStatus,
                        root,
                        out var orderedCurrentPaths,
                        out invalidStatusPathCount);

                    LogInvalidStatusPaths(invalidStatusPathCount, "unversioned check");

                    var unversionedPaths = ExtractExactStatusPaths(
                        orderedCurrentPaths,
                        normalizedCurrentStatus,
                        "?");

                    SVNIgnore ignoreModule = null;
                    try
                    {
                        ignoreModule = _ctx.Manager?.GetModule<SVNIgnore>();
                    }
                    catch (Exception ex)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Ignore check unavailable ({EscapeRichText(ex.Message)}).</color>");
                    }

                    if (unversionedPaths.Count > 0 && ignoreModule != null)
                    {
                        int before = unversionedPaths.Count;

                        unversionedPaths = unversionedPaths
                            .Where(p =>
                            {
                                try
                                {
                                    return !ignoreModule.IsPathIgnoredLocally(p);
                                }
                                catch
                                {
                                    return true;
                                }
                            })
                            .ToList();

                        int skippedIgnored = before - unversionedPaths.Count;
                        if (skippedIgnored > 0)
                        {
                            _ctx.Log(
                                $"<color={SVNColors.Dim}>Skipped {skippedIgnored} ignored unversioned item(s).</color>");
                        }
                    }

                    int unversionedBeforeNestedFilter = unversionedPaths.Count;
                    unversionedPaths = RemoveNestedPaths(unversionedPaths);

                    int nestedUnversioned =
                        unversionedBeforeNestedFilter - unversionedPaths.Count;

                    if (nestedUnversioned > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>{nestedUnversioned} nested unversioned item(s) will be added with their parent folder.</color>");
                    }

                    bool addedNewFiles = false;

                    if (unversionedPaths.Count > 0)
                    {
                        if (!EnsureRootStillCurrent(root))
                            return;

                        _ctx.Log($"Found {unversionedPaths.Count} new file(s). Adding to SVN...");
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Info}>Adding {unversionedPaths.Count} new item(s) to SVN...</color>");

                        string addTargetsFile = Path.Combine(
                            Path.GetTempPath(),
                            $"svn_add_{Guid.NewGuid():N}.txt");

                        try
                        {
                            await _ctx.Preparation
                                .WriteLinesTempFileAsync(addTargetsFile, unversionedPaths, token)
                                .ConfigureAwait(false);

                            await _ctx.Preparation
                                .RunPreparationCommandLiveAsync(
                                    $"add --parents --targets {QuoteSvnArg(addTargetsFile)}",
                                    root,
                                    token,
                                    "[3/4] Adding to SVN")
                                .ConfigureAwait(false);

                            addedNewFiles = true;

                            _ctx.Log($"<color={SVNColors.Success}>Indexing complete.</color>");
                            _ctx.SetCurrentFileText(
                                $"<color={SVNColors.Success}>Indexing complete.</color>");
                        }
                        finally
                        {
                            TryDeleteFile(addTargetsFile);
                        }
                    }
                    else
                    {
                        _ctx.Log($"<color={SVNColors.Success}>No new files to add.</color>");
                    }

                    // ---------------------------------------------------------
                    // Guard + explicit targets
                    // ---------------------------------------------------------
                    var statusForGuard = addedNewFiles
                        ? await SvnRunner
                            .GetFullStatusDictionaryAsync(root, true, token)
                            .ConfigureAwait(false)
                        : currentStatus;

                    token.ThrowIfCancellationRequested();

                    var normalizedGuardStatus = BuildNormalizedStatusMap(
                        statusForGuard,
                        root,
                        out var orderedGuardPaths,
                        out invalidStatusPathCount);

                    LogInvalidStatusPaths(invalidStatusPathCount, "pre-commit guard");

                    var candidateTargets = orderedGuardPaths
                        .Where(p => AnyStatusIn(normalizedGuardStatus[p], DisplayStatuses))
                        .ToList();

                    var eligibleTargets = candidateTargets
                        .Where(p => AnyStatusIn(normalizedGuardStatus[p], CommitStatuses))
                        .ToList();

                    if (candidateTargets.Count == 0)
                    {
                        _ctx.Log($"<color={SVNColors.Success}>No changes to commit.</color>");
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Success}>No changes to commit.</color>");
                        return;
                    }

                    bool guardNeeded =
                        eligibleTargets.Count > 0 ||
                        candidateTargets.Any(p =>
                            AnyStatusIn(normalizedGuardStatus[p], "C~!"));

                    if (!guardNeeded)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>No commit-eligible changes. Unversioned item(s) were ignored or not added.</color>");
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Warning}>No commit-eligible changes.</color>");
                        return;
                    }

                    var guardReport = await _ctx.Guard
                        .EvaluateAsync(root, candidateTargets, token, statusForGuard)
                        .ConfigureAwait(false);

                    _ctx.Guard.LogReport("Commit All", guardReport);

                    if (guardReport.HasHardBlockers)
                    {
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Error}>Commit blocked by pre-commit guard.</color>");
                        return;
                    }

                    var skipTargets =
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    AddSkipTargets(skipTargets, guardReport.LockedByOtherTargets, root);
                    AddSkipTargets(skipTargets, guardReport.LockedByMeDeletedTargets, root);
                    AddSkipTargets(skipTargets, guardReport.NeedsLockUnlockedTargets, root);
                    AddSkipTargets(skipTargets, guardReport.MissingTargets, root);

                    // Folder D nad pominietym plikiem tez odpada: jego
                    // usuniecia nie da sie commitowac, dopoki dziecko
                    // nadal istnieje w repozytorium.
                    var targetsToCommit = eligibleTargets
                        .Where(t => !skipTargets.Contains(t) &&
                                    !IsDeletedAncestorOfSkippedTarget(
                                        t, skipTargets, normalizedGuardStatus))
                        .ToList();

                    int skippedEligibleCount =
                        eligibleTargets.Count - targetsToCommit.Count;

                    if (targetsToCommit.Count == 0)
                    {
                        _ctx.Log(
                            skippedEligibleCount > 0
                                ? $"<color={SVNColors.Warning}>Nothing left to commit after skipping locked/missing item(s).</color>"
                                : $"<color={SVNColors.Warning}>No commit-eligible changes.</color>");

                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Warning}>Nothing left to commit.</color>");
                        return;
                    }

                    if (!EnsureRootStillCurrent(root))
                        return;

                    // ---------------------------------------------------------
                    // [4/4] Commit explicit targets only.
                    //
                    // Nigdy nie dopisujemy tutaj "." i nigdy nie robimy
                    // rekurencyjnego "commit .". CommitTargetsLiveAsync
                    // wysyla targety z --depth empty, wiec pominiety plik
                    // nie zostanie dociagniety przez folder nadrzedny.
                    // ---------------------------------------------------------
                    _ctx.Log("<b>[4/4]</b> Sending to server...");
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>[4/4]</b> Sending to server...</color>");

                    if (skippedEligibleCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Skipping {skippedEligibleCount} eligible item(s), committing {targetsToCommit.Count} explicit target(s) with --depth empty.</color>");
                    }
                    else
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>Committing {targetsToCommit.Count} explicit target(s) with --depth empty.</color>");
                    }

                    _ctx.LiveOutput.SetProgressCounters(0, targetsToCommit.Count);
                    _ctx.UiHelper.ShowProgressBar(0.02f);

                    await _ctx.Preparation
                        .CommitTargetsLiveAsync(
                            root,
                            targetsToCommit,
                            msgFile,
                            token,
                            targetsToCommit.Count)
                        .ConfigureAwait(false);

                    _ctx.UiHelper.UpdateProgress(1.0f);
                    _ctx.Preparation.FinalizeSuccessfulCommit();
                }
                catch (OperationCanceledException)
                {
                    _ctx.Log(
                        $"<color={SVNColors.Error}><b>[ABORTED]</b> Commit cancelled.</color>");
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Error}>Commit cancelled.</color>");

                    _ctx.Preparation.RunPostCancelCleanup(root);
                }
                catch (Exception ex)
                {
                    LogCommitError(ex);
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Error}>Commit failed.</color>");
                }
                finally
                {
                    ClearCtsSafe(localCts);
                    ctsCleared = true;

                    try
                    {
                        _ctx.UiHelper.HideProgressBar();
                    }
                    catch
                    {
                    }

                    TryDeleteFile(msgFile);

                    if (shouldRefreshAfterExit)
                    {
                        try
                        {
                            await _ctx.Preparation
                                .SafeRefreshStatusAsync()
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (Exception ex)
                        {
                            SVNLogBridge.LogWarning(
                                $"[Commit] Status refresh after Commit All failed: {ex.Message}");
                        }

                        try
                        {
                            await _ctx.Preparation
                                .RefreshStatusBarAsync()
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (Exception ex)
                        {
                            SVNLogBridge.LogWarning(
                                $"[Commit] Status bar refresh after Commit All failed: {ex.Message}");
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _ctx.Log(
                    $"<color={SVNColors.Error}><b>[ABORTED]</b> Commit cancelled.</color>");
                _ctx.SetCurrentFileText(
                    $"<color={SVNColors.Error}>Commit cancelled.</color>");
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError(
                    $"[Commit] CommitAll failed: {ex.Message}");
                LogCommitError(ex);
                _ctx.SetCurrentFileText(
                    $"<color={SVNColors.Error}>Commit failed.</color>");
            }
            finally
            {
                if (localCts != null && !ctsCleared)
                    ClearCtsSafe(localCts);

                try
                {
                    _ctx.ExitProcessing?.Invoke();
                }
                catch
                {
                }
            }
        }

        private string ReadCommitMessage()
        {
            try
            {
                return _ctx?.Ui?.CommitMessageInput?.text;
            }
            catch
            {
                return null;
            }
        }

        private bool EnsureRootStillCurrent(string root)
        {
            string currentRoot = NormalizeRoot(_ctx.Manager?.WorkingDir);

            if (string.Equals(root, currentRoot, StringComparison.OrdinalIgnoreCase))
                return true;

            _ctx.Log(
                $"<color={SVNColors.Error}>Working directory changed during commit. Operation aborted.</color>");
            _ctx.SetCurrentFileText(
                $"<color={SVNColors.Error}>Working directory changed. Commit aborted.</color>");
            return false;
        }

        private void ClearCtsSafe(CancellationTokenSource localCts)
        {
            if (localCts == null)
                return;

            try
            {
                if (_ctx.ClearCts != null)
                    _ctx.ClearCts(localCts);
                else
                    localCts.Dispose();
            }
            catch
            {
            }
        }

        private void LogInvalidStatusPaths(int count, string phase)
        {
            if (count <= 0)
                return;

            _ctx.Log(
                $"<color={SVNColors.Warning}>Warning: {count} status path(s) outside the working copy were ignored during {EscapeRichText(phase)}.</color>");
        }

        private void LogCommitError(Exception ex)
        {
            string message = ex?.Message ?? "Unknown error";

            if (message.IndexOf("E160037", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _ctx.Log(
                    $"<color={SVNColors.Error}><b>[LOCK ERROR]</b> E160037 - a locked file still blocks the commit.</color>");
                _ctx.Log(
                    $"<color={SVNColors.Warning}>Open the Lock panel: unlock your deleted files, or release/steal locks held by another user, then retry.</color>");
                _ctx.Log(
                    $"<color={SVNColors.Dim}>{EscapeRichText(TruncateForLog(message, 1000))}</color>");
            }
            else if (message.IndexOf("E155015", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _ctx.Log(
                    $"<color={SVNColors.Warning}><b>[BLOCKED]</b> Commit failed - unresolved conflict(s) remain.</color>");
                _ctx.Log(
                    $"<color={SVNColors.Warning}>Use the Resolve panel or Terminal (svn resolve) to fix them, then retry.</color>");
            }
            else if (message.IndexOf("E155010", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _ctx.Log(
                    $"<color={SVNColors.Warning}><b>[BLOCKED]</b> Commit failed - a target is not under version control.</color>");
                _ctx.Log(
                    $"<color={SVNColors.Dim}>{EscapeRichText(TruncateForLog(message, 1000))}</color>");
            }
            else
            {
                _ctx.Log(
                    $"<color={SVNColors.Warning}>Error:</color> {EscapeRichText(TruncateForLog(message, 1000))}");
            }
        }

        private static void AddSkipTargets(
            HashSet<string> skipTargets,
            IEnumerable<string> targets,
            string root)
        {
            if (skipTargets == null || targets == null)
                return;

            foreach (string target in targets)
            {
                if (string.IsNullOrWhiteSpace(target))
                    continue;

                if (NormalizeStatusPath(root, target, out string normalized))
                    skipTargets.Add(normalized);
                else
                    skipTargets.Add(target.Trim());
            }
        }

        private static bool IsDeletedAncestorOfSkippedTarget(
            string target,
            HashSet<string> skipTargets,
            Dictionary<string, string> statusByPath)
        {
            if (string.IsNullOrWhiteSpace(target) ||
                target == "." ||
                skipTargets == null ||
                skipTargets.Count == 0 ||
                statusByPath == null ||
                !statusByPath.TryGetValue(target, out string status) ||
                !IsDeleteOnlyStatus(status))
            {
                return false;
            }

            string prefix = target.TrimEnd('/') + "/";
            return skipTargets.Any(p =>
                p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsDeleteOnlyStatus(string status)
        {
            return !string.IsNullOrEmpty(status) &&
                   status.IndexOf('D') >= 0 &&
                   status.IndexOf('A') < 0 &&
                   status.IndexOf('M') < 0 &&
                   status.IndexOf('R') < 0;
        }

        private static Dictionary<string, string> BuildNormalizedStatusMap(
            Dictionary<string, (string status, string size)> statusDict,
            string root,
            out List<string> orderedPaths,
            out int invalidPathCount)
        {
            orderedPaths = new List<string>();
            invalidPathCount = 0;

            var result =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (statusDict == null)
                return result;

            foreach (var kv in statusDict)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;

                if (!NormalizeStatusPath(root, kv.Key, out string relPath))
                {
                    invalidPathCount++;
                    continue;
                }

                result.TryGetValue(relPath, out string existingStatus);

                if (existingStatus == null)
                    orderedPaths.Add(relPath);

                result[relPath] = MergeStatus(
                    existingStatus,
                    kv.Value.status);
            }

            return result;
        }

        private static List<string> ExtractExactStatusPaths(
            List<string> orderedPaths,
            Dictionary<string, string> normalizedStatus,
            string exactStatus)
        {
            if (orderedPaths == null || normalizedStatus == null)
                return new List<string>();

            return orderedPaths
                .Where(p =>
                    p != "." &&
                    normalizedStatus.TryGetValue(p, out string status) &&
                    status == exactStatus)
                .ToList();
        }

        private static List<string> RemoveNestedPaths(List<string> paths)
        {
            if (paths == null || paths.Count == 0)
                return new List<string>();

            var sorted = paths
                .Where(p => !string.IsNullOrWhiteSpace(p) && p != ".")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p.Count(c => c == '/'))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var result = new List<string>();
            var resultSet =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in sorted)
            {
                bool nested = false;
                int slash = path.IndexOf('/');

                while (slash > 0)
                {
                    string parent = path.Substring(0, slash);
                    if (resultSet.Contains(parent))
                    {
                        nested = true;
                        break;
                    }

                    slash = path.IndexOf('/', slash + 1);
                }

                if (nested)
                    continue;

                result.Add(path);
                resultSet.Add(path);
            }

            return result;
        }

        private static bool NormalizeStatusPath(
            string root,
            string rawPath,
            out string normalized)
        {
            normalized = null;

            if (string.IsNullOrWhiteSpace(rawPath))
                return false;

            string path = StripSurroundingQuotes(rawPath.Trim())
                .Replace('\\', '/')
                .Trim();

            if (string.IsNullOrWhiteSpace(path))
                return false;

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

                string relative = MakeRelative(root, rootedPath);
                if (relative == null)
                    return false;

                path = relative;

                if (string.IsNullOrWhiteSpace(path))
                {
                    normalized = ".";
                    return true;
                }
            }
            else if (IsDriveRelativePath(path))
            {
                return false;
            }

            var segments = new List<string>();

            foreach (string segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                    continue;

                if (segment == "..")
                {
                    if (segments.Count == 0)
                        return false;

                    segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                segments.Add(segment);
            }

            normalized = segments.Count == 0
                ? "."
                : string.Join("/", segments);

            return true;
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

        private static string MergeStatus(string existing, string current)
        {
            var chars = new List<char>();

            foreach (char c in (existing ?? string.Empty) + (current ?? string.Empty))
            {
                if (c == ' ' || chars.Contains(c))
                    continue;

                chars.Add(c);
            }

            return new string(chars.ToArray());
        }

        private static bool AnyStatusIn(string status, string set)
        {
            if (string.IsNullOrEmpty(status) || string.IsNullOrEmpty(set))
                return false;

            foreach (char c in status)
            {
                if (set.IndexOf(c) >= 0)
                    return true;
            }

            return false;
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

        private static string TruncateForLog(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
                return text ?? string.Empty;

            return text.Substring(0, maxLength) + "...";
        }
    }
}