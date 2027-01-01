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
    public sealed class SVNCommitSelectedOperation
    {
        private const string CommitStatuses = "MADR";

        private readonly SVNCommitContext _ctx;

        public SVNCommitSelectedOperation(SVNCommitContext ctx)
        {
            _ctx = ctx;
        }

        public async void ExecuteEntry()
        {
            if (_ctx == null || _ctx.IsInactive() || _ctx.IsProcessing())
                return;

            string rawMessage = ReadCommitMessage();
            string message = SanitizeCommitMessage(rawMessage);

            if (string.IsNullOrWhiteSpace(message))
            {
                _ctx.Log($"<color={SVNColors.Warning}>Error:</color> Please enter a commit message!");
                return;
            }

            if (!TryCreateSelectionSnapshot(out var snapshot))
            {
                _ctx.Log($"<color={SVNColors.Error}>Error:</color> Could not read current selection. Refresh the tree and try again.");
                return;
            }

            if (snapshot == null)
            {
                _ctx.Log($"<color={SVNColors.Error}>Error:</color> No tree data available. Refresh and try again.");
                return;
            }

            if (snapshot.Count == 0)
            {
                _ctx.Log($"<color={SVNColors.Error}>Nothing selected for commit.</color>");
                return;
            }

            try
            {
                await ExecuteAsync(message, snapshot).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"[Commit] CommitSelected failed: {ex.Message}");
            }
        }

        public async Task ExecuteAsync(string message)
        {
            if (_ctx == null || _ctx.IsInactive())
                return;

            if (!TryCreateSelectionSnapshot(out var snapshot) ||
                snapshot == null ||
                snapshot.Count == 0)
            {
                _ctx.Log($"<color={SVNColors.Error}>Nothing selected for commit.</color>");
                return;
            }

            await ExecuteAsync(message, snapshot).ConfigureAwait(false);
        }

        public async Task ExecuteAsync(
            string message,
            List<SvnTreeElement> selectionSnapshot)
        {
            if (_ctx == null || _ctx.IsInactive())
                return;

            if (_ctx.TryEnterProcessing == null ||
                _ctx.Preparation == null ||
                _ctx.Guard == null ||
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
                message = SanitizeCommitMessage(message);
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

                if (!EnsureRootStillCurrent(root))
                    return;

                var allElements = GetAllElementsSnapshot();

                // Jawny snapshot jest zrodlem prawdy. Pusty snapshot oznacza
                // "nic nie zaznaczono", a nie "wez to, co teraz jest checked".
                var selectedItems = selectionSnapshot != null
                    ? selectionSnapshot
                        .Where(e => e != null)
                        .Select(CloneElement)
                        .ToList()
                    : allElements
                        .Where(e => e != null && e.IsChecked)
                        .Select(CloneElement)
                        .ToList();

                if (selectedItems.Count == 0)
                {
                    _ctx.Log($"<color={SVNColors.Error}>Nothing selected for commit.</color>");
                    return;
                }

                msgFile = Path.Combine(
                    Path.GetTempPath(),
                    $"svn_msg_{Guid.NewGuid():N}.txt");

                try
                {
                    _ctx.UiHelper.ClearCommitConsole();
                    _ctx.LiveOutput.Reset();
                    _ctx.LiveOutput.SetRoot(root);
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>Preparing Commit Selected...</b></color>");

                    shouldRefreshAfterExit = true;

                    await _ctx.Preparation
                        .WriteTextTempFileAsync(msgFile, message, token)
                        .ConfigureAwait(false);

                    _ctx.Log("<b>Initiating Commit Selected...</b>");
                    _ctx.Log(
                        $"<color={SVNColors.Dim}>Selected: {selectedItems.Count} item(s)</color>");

                    bool cleanupOk = await _ctx.Preparation
                        .CleanupWorkingCopy(
                            root,
                            token,
                            "<b>[1/4]</b> Cleaning up working copy...")
                        .ConfigureAwait(false);

                    if (!cleanupOk)
                        return;

                    // ---------------------------------------------------------
                    // [2/4] Fresh status + missing -> scheduled deletion
                    // ---------------------------------------------------------
                    _ctx.Log("<b>[2/4]</b> Synchronizing selected tree...");
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>[2/4]</b> Synchronizing selected tree...</color>");

                    var rawFreshStatus = await GetFreshStatusAsync(root, token)
                        .ConfigureAwait(false);
                    var freshStatus = BuildFreshStatus(root, rawFreshStatus);
                    LogInvalidStatusPaths(freshStatus.InvalidPathCount, "selected tree sync");

                    var targets = BuildInitialTargets(
                        root,
                        selectedItems,
                        allElements,
                        freshStatus,
                        out int invalidSelectedCount,
                        out int staleSelectedCount,
                        out int expandedCount);

                    if (invalidSelectedCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Warning: {invalidSelectedCount} selected path(s) were invalid or outside the working copy and were skipped.</color>");
                    }

                    if (staleSelectedCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Warning: {staleSelectedCount} selected item(s) no longer have pending changes and were skipped.</color>");
                    }

                    if (expandedCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>Expanded selected folder(s) to {expandedCount} pending descendant(s).</color>");
                    }

                    if (targets.Order.Count == 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>No valid selected changes left to commit.</color>");
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Warning}>No valid selected changes.</color>");
                        return;
                    }

                    var blockedTargets = targets.InOrder()
                        .Where(t => AnyStatusIn(
                            GetTargetStatus(root, t, freshStatus),
                            "C~"))
                        .ToList();

                    if (blockedTargets.Count > 0)
                    {
                        LogBlockedTargets(blockedTargets, freshStatus);
                        return;
                    }

                    var missingRelPaths = targets.InOrder()
                        .Where(t => t.Path != "." &&
                                    IsMissingStatus(GetTargetStatus(root, t, freshStatus)))
                        .Select(t => t.Path)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (missingRelPaths.Count > 0 && !EnsureRootStillCurrent(root))
                        return;

                    await _ctx.Preparation
                        .ScheduleMissingForDeletion(
                            root,
                            missingRelPaths,
                            token,
                            "<b>[2/4]</b> Scheduling missing files for deletion...")
                        .ConfigureAwait(false);

                    if (missingRelPaths.Count > 0)
                    {
                        rawFreshStatus = await GetFreshStatusAsync(root, token)
                            .ConfigureAwait(false);
                        freshStatus = BuildFreshStatus(root, rawFreshStatus);
                        LogInvalidStatusPaths(
                            freshStatus.InvalidPathCount,
                            "missing deletion sync");
                    }

                    // ---------------------------------------------------------
                    // [3/4] Unversioned -> add, then expand added children
                    // ---------------------------------------------------------
                    _ctx.Log("<b>[3/4]</b> Synchronizing final commit tree...");
                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>[3/4]</b> Synchronizing final commit tree...</color>");

                    var ignoreModule = GetIgnoreModule();

                    var toAdd = PrepareAddTargets(
                        root,
                        targets,
                        freshStatus,
                        ignoreModule,
                        out var addScopePaths,
                        out int ignoredRemovedCount,
                        out int addMissingOnDiskCount);

                    if (ignoredRemovedCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>Skipped {ignoredRemovedCount} locally ignored unversioned item(s).</color>");
                    }

                    if (addMissingOnDiskCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Warning: {addMissingOnDiskCount} selected unversioned item(s) missing on disk were skipped.</color>");
                    }

                    if (toAdd.Count > 0)
                    {
                        if (!EnsureRootStillCurrent(root))
                            return;

                        _ctx.Log(
                            $"Adding {toAdd.Count} selected new item(s) to SVN...");
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Info}>[3/4] Adding {toAdd.Count} selected new item(s) to SVN...</color>");

                        string addTargetsFile = Path.Combine(
                            Path.GetTempPath(),
                            $"svn_commit_add_{Guid.NewGuid():N}.txt");

                        try
                        {
                            await _ctx.Preparation
                                .WriteLinesTempFileAsync(addTargetsFile, toAdd, token)
                                .ConfigureAwait(false);

                            await _ctx.Preparation
                                .RunPreparationCommandLiveAsync(
                                    $"add --parents --targets {QuoteSvnArg(addTargetsFile)}",
                                    root,
                                    token,
                                    "[3/4] Adding to SVN")
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            TryDeleteFile(addTargetsFile);
                        }

                        rawFreshStatus = await GetFreshStatusAsync(root, token)
                            .ConfigureAwait(false);
                        freshStatus = BuildFreshStatus(root, rawFreshStatus);
                        LogInvalidStatusPaths(
                            freshStatus.InvalidPathCount,
                            "added files sync");
                    }
                    else
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Success}>No selected new files to add.</color>");
                    }

                    ExpandAfterAdd(
                        targets,
                        freshStatus,
                        addScopePaths,
                        ignoreModule,
                        out int addedDescendantCount,
                        out int ignoredAddedCount);

                    if (addedDescendantCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>Added {addedDescendantCount} descendant(s) from selected new folder(s) to the commit.</color>");
                    }

                    if (ignoredAddedCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>Skipped {ignoredAddedCount} locally ignored descendant(s) from selected new folder(s).</color>");
                    }

                    RemoveNonDisplayTargets(
                        root,
                        targets,
                        freshStatus,
                        out int removedAfterPreparationCount);

                    if (removedAfterPreparationCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Warning: {removedAfterPreparationCount} target(s) no longer have pending changes after preparation and were skipped.</color>");
                    }

                    var finalTargets = targets.InOrder();

                    if (finalTargets.Count == 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>No existing targets left to commit.</color>");
                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Warning}>No targets left to commit.</color>");
                        return;
                    }

                    // ---------------------------------------------------------
                    // Guard na finalnych targetach, po delete/add/expand.
                    // ---------------------------------------------------------
                    var guardReport = await _ctx.Guard
                        .EvaluateAsync(
                            root,
                            finalTargets.Select(t => t.Path),
                            token,
                            rawFreshStatus)
                        .ConfigureAwait(false);

                    _ctx.Guard.LogReport("Commit Selected", guardReport);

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

                    var eligibleBeforeSkip = finalTargets
                        .Where(t => AnyStatusIn(
                            GetTargetStatus(root, t, freshStatus),
                            CommitStatuses))
                        .ToList();

                    int notEligibleCount =
                        finalTargets.Count - eligibleBeforeSkip.Count;

                    if (notEligibleCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Dim}>{notEligibleCount} target(s) are not commit-eligible after preparation (missing/unversioned).</color>");
                    }

                    // Folder D nad pominietym plikiem tez odpada: jego
                    // usuniecia nie da sie commitowac, dopoki dziecko
                    // nadal istnieje w repozytorium.
                    var eligibleTargets = eligibleBeforeSkip
                        .Where(t => !skipTargets.Contains(t.Path) &&
                                    !IsDeletedAncestorOfSkippedTarget(
                                        t.Path,
                                        GetTargetStatus(root, t, freshStatus),
                                        skipTargets))
                        .ToList();

                    int skippedEligibleCount =
                        eligibleBeforeSkip.Count - eligibleTargets.Count;

                    var missingOnDiskTargets = eligibleTargets
                        .Where(t =>
                        {
                            string status = GetTargetStatus(root, t, freshStatus);
                            return !IsDeleteOnlyStatus(status) &&
                                   !PathExists(root, t.Path);
                        })
                        .ToList();

                    if (missingOnDiskTargets.Count > 0)
                    {
                        var missingSet = new HashSet<string>(
                            missingOnDiskTargets.Select(t => t.Path),
                            StringComparer.OrdinalIgnoreCase);

                        eligibleTargets = eligibleTargets
                            .Where(t => !missingSet.Contains(t.Path))
                            .ToList();

                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Warning: {missingOnDiskTargets.Count} selected path(s) missing on disk were skipped.</color>");
                    }

                    if (eligibleTargets.Count == 0)
                    {
                        _ctx.Log(
                            skippedEligibleCount > 0
                                ? $"<color={SVNColors.Warning}>Nothing left to commit after skipping locked/missing item(s).</color>"
                                : $"<color={SVNColors.Warning}>No commit-eligible selected changes.</color>");

                        _ctx.SetCurrentFileText(
                            $"<color={SVNColors.Warning}>Nothing left to commit.</color>");
                        return;
                    }

                    if (!EnsureRootStillCurrent(root))
                        return;

                    eligibleTargets = eligibleTargets
                        .OrderBy(t => t.Path, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var actualTargetPaths = eligibleTargets
                        .Select(t => t.Path)
                        .ToList();

                    int dirTargetCount = eligibleTargets.Count(t =>
                        t.IsFolder ||
                        IsFreshDirectory(freshStatus, t.Path) ||
                        Directory.Exists(ResolvePhysicalPath(root, t.Path)));

                    int fileTargetCount =
                        eligibleTargets.Count - dirTargetCount;

                    string dirsPart = dirTargetCount > 0
                        ? $" + {dirTargetCount} folder(s) [structure]"
                        : string.Empty;

                    _ctx.Log(
                        $"<color={SVNColors.Header}>Commit targets: {fileTargetCount} file(s){dirsPart} = {actualTargetPaths.Count} total</color>");

                    if (skippedEligibleCount > 0)
                    {
                        _ctx.Log(
                            $"<color={SVNColors.Warning}>Skipping {skippedEligibleCount} eligible item(s), committing {actualTargetPaths.Count} explicit target(s) with --depth empty.</color>");
                    }

                    _ctx.SetCurrentFileText(
                        $"<color={SVNColors.Header}><b>[4/4]</b> Sending {actualTargetPaths.Count} target(s) to server...</color>");

                    _ctx.LiveOutput.SetProgressCounters(0, actualTargetPaths.Count);
                    _ctx.UiHelper.ShowProgressBar(0.02f);

                    await _ctx.Preparation
                        .CommitTargetsLiveAsync(
                            root,
                            actualTargetPaths,
                            msgFile,
                            token,
                            actualTargetPaths.Count)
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
                                $"[Commit] Status refresh after Commit Selected failed: {ex.Message}");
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
                                $"[Commit] Status bar refresh after Commit Selected failed: {ex.Message}");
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
                    $"[Commit] CommitSelected failed: {ex.Message}");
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

        private bool TryCreateSelectionSnapshot(
            out List<SvnTreeElement> snapshot)
        {
            snapshot = null;

            try
            {
                var current = _ctx.Manager?
                    .GetModule<SVNStatus>()?
                    .GetCurrentData();

                if (current != null)
                {
                    snapshot = current
                        .Where(e => e != null &&
                                    e.IsChecked &&
                                    !string.IsNullOrWhiteSpace(e.FullPath))
                        .Select(CloneElement)
                        .ToList();
                }

                return true;
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError(
                    $"[Commit] Snapshot failed: {ex.Message}");
                snapshot = null;
                return false;
            }
        }

        private List<SvnTreeElement> GetAllElementsSnapshot()
        {
            try
            {
                var current = _ctx.Manager?
                    .GetModule<SVNStatus>()?
                    .GetCurrentData();

                if (current == null)
                    return new List<SvnTreeElement>();

                return current
                    .Where(e => e != null)
                    .Select(CloneElement)
                    .ToList();
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogWarning(
                    $"[Commit] Could not read status tree: {ex.Message}");
                return new List<SvnTreeElement>();
            }
        }

        private static SvnTreeElement CloneElement(SvnTreeElement e)
        {
            if (e == null)
                return null;

            return new SvnTreeElement
            {
                FullPath = e.FullPath,
                Name = e.Name,
                Status = e.Status,
                IsChecked = e.IsChecked,
                IsFolder = e.IsFolder,
                Depth = e.Depth,
                IsExpanded = e.IsExpanded
            };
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

        private SVNIgnore GetIgnoreModule()
        {
            try
            {
                return _ctx.Manager?.GetModule<SVNIgnore>();
            }
            catch (Exception ex)
            {
                _ctx.Log(
                    $"<color={SVNColors.Warning}>Ignore check unavailable ({EscapeRichText(ex.Message)}).</color>");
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

        private async Task<Dictionary<string, (string status, string size)>>
            GetFreshStatusAsync(string root, CancellationToken token)
        {
            var dict = await SvnRunner
                .GetFullStatusDictionaryAsync(root, true, token)
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            return dict ??
                   new Dictionary<string, (string status, string size)>(
                       StringComparer.OrdinalIgnoreCase);
        }

        private TargetSet BuildInitialTargets(
            string root,
            List<SvnTreeElement> selectedItems,
            List<SvnTreeElement> allElements,
            FreshStatus freshStatus,
            out int invalidSelectedCount,
            out int staleSelectedCount,
            out int expandedCount)
        {
            invalidSelectedCount = 0;
            staleSelectedCount = 0;
            expandedCount = 0;

            var allTargets = new TargetSet();

            foreach (var element in allElements ?? new List<SvnTreeElement>())
            {
                if (element == null ||
                    string.IsNullOrWhiteSpace(element.FullPath))
                {
                    continue;
                }

                if (!NormalizeSelectedPath(root, element.FullPath, out string path))
                    continue;

                allTargets.AddOrMerge(
                    path,
                    isFolder: element.IsFolder,
                    snapshotStatus: element.Status);
            }

            var targets = new TargetSet();

            foreach (var item in selectedItems ?? new List<SvnTreeElement>())
            {
                if (item == null || string.IsNullOrWhiteSpace(item.FullPath))
                {
                    invalidSelectedCount++;
                    continue;
                }

                if (!NormalizeSelectedPath(root, item.FullPath, out string path))
                {
                    invalidSelectedCount++;
                    continue;
                }

                bool isFolder =
                    item.IsFolder ||
                    (allTargets.ByPath.TryGetValue(path, out var allInfo) &&
                     allInfo.IsFolder) ||
                    IsFreshDirectory(freshStatus, path) ||
                    Directory.Exists(ResolvePhysicalPath(root, path));

                targets.AddOrMerge(
                    path,
                    explicitTarget: true,
                    isFolder: isFolder,
                    snapshotStatus: item.Status);
            }

            var selectedAncestors =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var target in targets.InOrder())
            {
                foreach (string ancestor in GetAncestorPaths(target.Path, true))
                    selectedAncestors.Add(ancestor);
            }

            var scopePaths =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var target in targets.InOrder())
            {
                // Root oznacza tylko zmiane roota. Folder bez zaznaczonych
                // dzieci oznacza caly folder.
                if (target.Path == "." || !target.IsFolder)
                    continue;

                if (selectedAncestors.Contains(target.Path))
                    continue;

                target.FolderScope = true;
                scopePaths.Add(target.Path);
            }

            if (scopePaths.Count > 0)
            {
                foreach (string freshPath in freshStatus.OrderedPaths)
                {
                    if (freshPath == ".")
                        continue;

                    string status = freshStatus.StatusByPath[freshPath];
                    if (!AnyStatusIn(status, DisplayStatuses))
                        continue;

                    if (!HasAncestorInSet(freshPath, scopePaths))
                        continue;

                    bool existed = targets.ByPath.ContainsKey(freshPath);

                    bool isFolder =
                        IsFreshDirectory(freshStatus, freshPath) ||
                        (allTargets.ByPath.TryGetValue(freshPath, out var allInfo) &&
                         allInfo.IsFolder);

                    targets.AddOrMerge(
                        freshPath,
                        expanded: true,
                        isFolder: isFolder);

                    if (!existed)
                        expandedCount++;
                }
            }

            // Rodzic ?/A jest potrzebny, zeby dziecko dalo sie commitowac.
            // Rodzica ! celowo nie dokladamy przy zaznaczeniu samego dziecka.
            foreach (string targetPath in targets.Order.ToList())
            {
                foreach (string ancestor in GetAncestorPaths(targetPath, false))
                {
                    if (!freshStatus.StatusByPath.TryGetValue(
                            ancestor,
                            out string ancestorStatus))
                    {
                        continue;
                    }

                    if ((ancestorStatus.IndexOf('?') >= 0 ||
                         ancestorStatus.IndexOf('A') >= 0) &&
                        !AnyStatusIn(ancestorStatus, "C~"))
                    {
                        targets.AddOrMerge(
                            ancestor,
                            injectedAncestor: true,
                            isFolder: true);
                    }
                }
            }

            foreach (var target in targets.InOrder())
            {
                string status = GetTargetStatus(root, target, freshStatus);
                if (AnyStatusIn(status, DisplayStatuses))
                    continue;

                bool hasDescendantTarget = targets.InOrder().Any(other =>
                    other.Path != target.Path &&
                    IsDescendantPath(other.Path, target.Path));

                if (target.Explicit && !hasDescendantTarget)
                    staleSelectedCount++;

                targets.Remove(target.Path);
            }

            return targets;
        }

        private List<string> PrepareAddTargets(
            string root,
            TargetSet targets,
            FreshStatus freshStatus,
            SVNIgnore ignoreModule,
            out List<string> addScopePaths,
            out int ignoredRemovedCount,
            out int missingOnDiskCount)
        {
            addScopePaths = new List<string>();
            ignoredRemovedCount = 0;
            missingOnDiskCount = 0;

            var directCandidates = new List<TargetInfo>();

            foreach (var target in targets.InOrder())
            {
                string status = GetTargetStatus(root, target, freshStatus);
                if (!IsUnversionedStatus(status))
                    continue;

                // Sam dokladany rodzic ? zostanie dodany przez add --parents
                // dziecka, nie dodajemy go osobno.
                if (!target.Explicit && !target.Expanded)
                    continue;

                if (!PathExists(root, target.Path))
                {
                    targets.Remove(target.Path);
                    missingOnDiskCount++;
                    continue;
                }

                if (IsIgnored(ignoreModule, target.Path))
                {
                    if (target.IsFolder &&
                        HasExplicitOrExpandedDescendant(targets, target.Path))
                    {
                        target.InjectedAncestor = true;
                        continue;
                    }

                    RemoveExpandedDescendants(targets, target.Path);
                    targets.Remove(target.Path);
                    ignoredRemovedCount++;
                    continue;
                }

                directCandidates.Add(target);
            }

            var sortedCandidates = directCandidates
                .OrderBy(t => t.Path.Count(c => c == '/'))
                .ThenBy(t => t.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var selectedAddSet =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toAdd = new List<string>();

            foreach (var candidate in sortedCandidates)
            {
                if (HasAncestorInSet(candidate.Path, selectedAddSet))
                    continue;

                selectedAddSet.Add(candidate.Path);
                toAdd.Add(candidate.Path);

                if (candidate.IsFolder ||
                    Directory.Exists(ResolvePhysicalPath(root, candidate.Path)))
                {
                    addScopePaths.Add(candidate.Path);
                }
            }

            return toAdd;
        }

        private void ExpandAfterAdd(
            TargetSet targets,
            FreshStatus freshStatus,
            List<string> addScopePaths,
            SVNIgnore ignoreModule,
            out int addedDescendantCount,
            out int ignoredAddedCount)
        {
            addedDescendantCount = 0;
            ignoredAddedCount = 0;

            if (addScopePaths != null && addScopePaths.Count > 0)
            {
                var scopeSet = new HashSet<string>(
                    addScopePaths,
                    StringComparer.OrdinalIgnoreCase);

                var candidatePaths = freshStatus.OrderedPaths
                    .Where(p =>
                        p != "." &&
                        !targets.ByPath.ContainsKey(p) &&
                        HasAncestorInSet(p, scopeSet) &&
                        AnyStatusIn(
                            freshStatus.StatusByPath[p],
                            CommitStatuses))
                    .ToList();

                var ignoredSet = new HashSet<string>(
                    candidatePaths.Where(p => IsIgnored(ignoreModule, p)),
                    StringComparer.OrdinalIgnoreCase);

                var keepAncestorSet =
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var target in targets.InOrder())
                {
                    if (!target.Explicit)
                        continue;

                    foreach (string ancestor in GetAncestorPaths(target.Path, false))
                        keepAncestorSet.Add(ancestor);
                }

                foreach (string candidate in candidatePaths)
                {
                    if (ignoredSet.Contains(candidate))
                        continue;

                    foreach (string ancestor in GetAncestorPaths(candidate, false))
                        keepAncestorSet.Add(ancestor);
                }

                foreach (string candidate in candidatePaths)
                {
                    if (ignoredSet.Contains(candidate) &&
                        !keepAncestorSet.Contains(candidate))
                    {
                        ignoredAddedCount++;
                        continue;
                    }

                    targets.AddOrMerge(
                        candidate,
                        expanded: true,
                        isFolder: IsFreshDirectory(freshStatus, candidate));

                    addedDescendantCount++;
                }
            }

            foreach (string targetPath in targets.Order.ToList())
            {
                foreach (string ancestor in GetAncestorPaths(targetPath, false))
                {
                    if (!freshStatus.StatusByPath.TryGetValue(
                            ancestor,
                            out string ancestorStatus))
                    {
                        continue;
                    }

                    if (ancestorStatus.IndexOf('A') >= 0 &&
                        !AnyStatusIn(ancestorStatus, "C~"))
                    {
                        targets.AddOrMerge(
                            ancestor,
                            injectedAncestor: true,
                            isFolder: true);
                    }
                }
            }

            foreach (var target in targets.InOrder())
            {
                if (IsFreshDirectory(freshStatus, target.Path))
                    target.IsFolder = true;
            }
        }

        private void RemoveNonDisplayTargets(
            string root,
            TargetSet targets,
            FreshStatus freshStatus,
            out int removedCount)
        {
            removedCount = 0;

            foreach (var target in targets.InOrder())
            {
                string status = GetTargetStatus(root, target, freshStatus);
                if (AnyStatusIn(status, DisplayStatuses))
                    continue;

                targets.Remove(target.Path);
                removedCount++;
            }
        }

        private void LogBlockedTargets(
            List<TargetInfo> blockedTargets,
            FreshStatus freshStatus)
        {
            bool hasConflict = blockedTargets.Any(t =>
                GetTargetStatusForLog(t, freshStatus).IndexOf('C') >= 0);

            _ctx.Log(
                $"<color={SVNColors.Error}><b>COMMIT BLOCKED</b> - {blockedTargets.Count} conflicted/obstructed item(s) in the selected scope.</color>");

            // Pelna lista, bez limitu. Jeden wpis do konsoli zamiast
            // osobnego Log na kazda sciezke.
            var sb = new StringBuilder(
                Math.Min(blockedTargets.Count, 4096) * 64 + 64);

            foreach (var target in blockedTargets)
            {
                string status = GetTargetStatusForLog(target, freshStatus);
                sb.AppendLine(
                    $"  <color={SVNColors.Error}>[{EscapeRichText(status)}]</color> {EscapeRichText(target.Path)}");
            }

            _ctx.Log(sb.ToString());

            _ctx.Log(
                $"<color={SVNColors.Warning}>Resolve/fix them first, then retry Commit Selected.</color>");
            _ctx.SetCurrentFileText(
                $"<color={SVNColors.Error}>Commit blocked by conflicted/obstructed item(s).</color>");

            if (hasConflict)
            {
                _ctx.UiHelper.PostSafe(() =>
                {
                    try { _ctx.Manager?.PanelHandler?.Button_OpenResolve(); }
                    catch { }
                });
            }
        }

        private static string GetTargetStatusForLog(
            TargetInfo target,
            FreshStatus freshStatus)
        {
            return freshStatus.StatusByPath.TryGetValue(target.Path, out string status)
                ? status
                : target.SnapshotStatus;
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
                    $"<color={SVNColors.Dim}>{EscapeRichText(message)}</color>");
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
                    $"<color={SVNColors.Dim}>{EscapeRichText(message)}</color>");
            }
            else
            {
                _ctx.Log(
                    $"<color={SVNColors.Warning}>Error:</color> {EscapeRichText(message)}");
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

                if (NormalizeSelectedPath(root, target, out string normalized))
                    skipTargets.Add(normalized);
                else
                    skipTargets.Add(target.Trim());
            }
        }

        private static bool IsDeletedAncestorOfSkippedTarget(
            string targetPath,
            string status,
            HashSet<string> skipTargets)
        {
            if (!IsDeleteOnlyStatus(status) ||
                skipTargets == null ||
                skipTargets.Count == 0)
            {
                return false;
            }

            return skipTargets.Any(p => IsDescendantPath(p, targetPath));
        }

        private static FreshStatus BuildFreshStatus(
            string root,
            Dictionary<string, (string status, string size)> rawStatus)
        {
            var fresh = new FreshStatus();

            if (rawStatus == null)
                return fresh;

            foreach (var kv in rawStatus)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;

                if (!NormalizeSelectedPath(root, kv.Key, out string path))
                {
                    fresh.InvalidPathCount++;
                    continue;
                }

                if (!fresh.StatusByPath.ContainsKey(path))
                {
                    fresh.OrderedPaths.Add(path);
                    fresh.StatusByPath[path] = string.Empty;
                    fresh.IsDirectoryByPath[path] = false;
                }

                fresh.StatusByPath[path] = MergeStatusChars(
                    fresh.StatusByPath[path],
                    kv.Value.status);

                if (string.Equals(
                        kv.Value.size,
                        "DIR",
                        StringComparison.OrdinalIgnoreCase))
                {
                    fresh.IsDirectoryByPath[path] = true;
                }
            }

            return fresh;
        }

        private static string GetTargetStatus(
            string root,
            TargetInfo target,
            FreshStatus freshStatus)
        {
            if (target == null)
                return string.Empty;

            if (freshStatus.StatusByPath.TryGetValue(
                    target.Path,
                    out string status))
            {
                return status;
            }

            // svn status pokazuje folder ? raz, bez dzieci. Zaznaczone
            // dziecko takiego folderu nadal jest ? , jesli istnieje.
            bool snapshotWasNew =
                target.SnapshotStatus.IndexOf('?') >= 0 ||
                target.SnapshotStatus.IndexOf('A') >= 0;

            if (snapshotWasNew &&
                PathExists(root, target.Path) &&
                HasAncestorWithStatus(target.Path, freshStatus, '?'))
            {
                return "?";
            }

            return string.Empty;
        }

        private static bool HasAncestorWithStatus(
            string path,
            FreshStatus freshStatus,
            char statusChar)
        {
            foreach (string ancestor in GetAncestorPaths(path, false))
            {
                if (freshStatus.StatusByPath.TryGetValue(
                        ancestor,
                        out string status) &&
                    status.IndexOf(statusChar) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool HasExplicitOrExpandedDescendant(
            TargetSet targets,
            string ancestorPath)
        {
            return targets.InOrder().Any(t =>
                (t.Explicit || t.Expanded) &&
                IsDescendantPath(t.Path, ancestorPath));
        }

        private static void RemoveExpandedDescendants(
            TargetSet targets,
            string ancestorPath)
        {
            foreach (var target in targets.InOrder())
            {
                if (target.Expanded &&
                    !target.Explicit &&
                    IsDescendantPath(target.Path, ancestorPath))
                {
                    targets.Remove(target.Path);
                }
            }
        }

        private static bool IsIgnored(SVNIgnore ignoreModule, string path)
        {
            if (ignoreModule == null)
                return false;

            try
            {
                return ignoreModule.IsPathIgnoredLocally(path);
            }
            catch
            {
                return false;
            }
        }

        private static bool PathExists(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string fullNative = ResolvePhysicalPath(root, path);
            return !string.IsNullOrWhiteSpace(fullNative) &&
                   (File.Exists(fullNative) || Directory.Exists(fullNative));
        }

        private static bool IsFreshDirectory(
            FreshStatus freshStatus,
            string path)
        {
            return freshStatus != null &&
                   freshStatus.IsDirectoryByPath.TryGetValue(path, out bool isDir) &&
                   isDir;
        }

        private static List<string> GetAncestorPaths(
            string path,
            bool includeRoot)
        {
            var result = new List<string>();

            if (string.IsNullOrWhiteSpace(path) || path == ".")
                return result;

            if (includeRoot)
                result.Add(".");

            string[] parts = path.Split('/');
            string current = string.Empty;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                current = string.IsNullOrEmpty(current)
                    ? parts[i]
                    : current + "/" + parts[i];

                result.Add(current);
            }

            return result;
        }

        private static bool HasAncestorInSet(
            string path,
            HashSet<string> ancestorSet)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                path == "." ||
                ancestorSet == null ||
                ancestorSet.Count == 0)
            {
                return false;
            }

            foreach (string ancestor in GetAncestorPaths(path, true))
            {
                if (ancestorSet.Contains(ancestor))
                    return true;
            }

            return false;
        }

        private static bool IsDescendantPath(string path, string ancestorPath)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                   !string.IsNullOrWhiteSpace(ancestorPath) &&
                   ancestorPath != "." &&
                   path.StartsWith(
                       ancestorPath + "/",
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool NormalizeSelectedPath(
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

            if (string.Equals(path, ".svn-root", StringComparison.OrdinalIgnoreCase))
            {
                normalized = ".";
                return true;
            }

            if (path.StartsWith(".svn-root/", StringComparison.OrdinalIgnoreCase))
                path = path.Substring(".svn-root/".Length);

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

            if (string.Equals(
                    normalized,
                    ".svn-root",
                    StringComparison.OrdinalIgnoreCase))
            {
                normalized = ".";
            }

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

        private static string MergeStatusChars(string existing, string current)
        {
            var chars = new List<char>();

            foreach (char c in (existing ?? string.Empty) +
                               (current ?? string.Empty))
            {
                if (c == ' ' || chars.Contains(c))
                    continue;

                chars.Add(c);
            }

            return new string(chars.ToArray());
        }

        private static string MergeSnapshotStatus(
            string existing,
            string current)
        {
            existing ??= string.Empty;

            if (string.IsNullOrWhiteSpace(current) ||
                string.Equals(
                    current.Trim(),
                    "DIR",
                    StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }

            string trimmed = current.Trim();
            if (trimmed.Length != 1 ||
                DisplayStatuses.IndexOf(trimmed[0]) < 0)
            {
                return existing;
            }

            return MergeStatusChars(existing, trimmed);
        }

        private static bool AnyStatusIn(string status, string set)
        {
            if (string.IsNullOrEmpty(status) ||
                string.IsNullOrEmpty(set))
            {
                return false;
            }

            foreach (char c in status)
            {
                if (set.IndexOf(c) >= 0)
                    return true;
            }

            return false;
        }

        private static bool IsMissingStatus(string status)
        {
            return !string.IsNullOrEmpty(status) &&
                   status.IndexOf('!') >= 0 &&
                   !AnyStatusIn(status, "MADR C~".Replace(" ", string.Empty));
        }

        private static bool IsUnversionedStatus(string status)
        {
            return !string.IsNullOrEmpty(status) &&
                   status.IndexOf('?') >= 0 &&
                   !AnyStatusIn(status, "MADRC~!");
        }

        private static bool IsDeleteOnlyStatus(string status)
        {
            return !string.IsNullOrEmpty(status) &&
                   status.IndexOf('D') >= 0 &&
                   !AnyStatusIn(status, "MAR");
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


        private sealed class TargetInfo
        {
            public string Path;
            public string SnapshotStatus = string.Empty;
            public bool Explicit;
            public bool Expanded;
            public bool InjectedAncestor;
            public bool FolderScope;
            public bool IsFolder;
        }

        private sealed class TargetSet
        {
            public readonly Dictionary<string, TargetInfo> ByPath =
                new Dictionary<string, TargetInfo>(
                    StringComparer.OrdinalIgnoreCase);

            public readonly List<string> Order = new List<string>();

            public TargetInfo AddOrMerge(
                string path,
                bool explicitTarget = false,
                bool expanded = false,
                bool injectedAncestor = false,
                bool isFolder = false,
                string snapshotStatus = null)
            {
                if (!ByPath.TryGetValue(path, out var target))
                {
                    target = new TargetInfo { Path = path };
                    ByPath[path] = target;
                    Order.Add(path);
                }

                target.Explicit |= explicitTarget;
                target.Expanded |= expanded;
                target.InjectedAncestor |= injectedAncestor;
                target.IsFolder |= isFolder;
                target.SnapshotStatus =
                    SVNCommitSelectedOperation.MergeSnapshotStatus(
                        target.SnapshotStatus,
                        snapshotStatus);

                return target;
            }

            public bool Remove(string path)
            {
                if (!ByPath.Remove(path))
                    return false;

                Order.Remove(path);
                return true;
            }

            public List<TargetInfo> InOrder()
            {
                var result = new List<TargetInfo>(Order.Count);

                foreach (string path in Order)
                {
                    if (ByPath.TryGetValue(path, out var target))
                        result.Add(target);
                }

                return result;
            }
        }

        private sealed class FreshStatus
        {
            public readonly Dictionary<string, string> StatusByPath =
                new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);

            public readonly Dictionary<string, bool> IsDirectoryByPath =
                new Dictionary<string, bool>(
                    StringComparer.OrdinalIgnoreCase);

            public readonly List<string> OrderedPaths =
                new List<string>();

            public int InvalidPathCount;
        }
    }
}