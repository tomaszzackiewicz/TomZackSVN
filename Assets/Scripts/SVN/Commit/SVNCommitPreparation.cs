using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public sealed class SVNCommitPreparation
    {
        private readonly SVNUI _ui;
        private readonly SVNManager _manager;
        private readonly SVNCommitUi _uiHelper;
        private readonly SVNCommitLiveOutput _liveOutput;
        private readonly Func<bool> _isInactive;
        private readonly Func<bool> _tryEnterProcessing;
        private readonly Action _exitProcessing;
        private readonly Func<CancellationTokenSource, CancellationToken> _replaceCts;
        private readonly Action<CancellationTokenSource> _clearCts;
        private readonly Func<bool> _isProcessing;

        private long _lastPreparationUiTick;
        private int _postCancelCleanupRunning;
        private const int CommitUiThrottleMs = 50;

        private static readonly System.Diagnostics.Stopwatch PreparationClock =
            System.Diagnostics.Stopwatch.StartNew();

        private static readonly Regex CommittedRevisionRegex =
            new Regex(
                @"Committed revision\s+(\d+)",
                RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public SVNCommitPreparation(
            SVNUI ui,
            SVNManager manager,
            SVNCommitUi uiHelper,
            SVNCommitLiveOutput liveOutput,
            Func<bool> isInactive,
            Func<bool> tryEnterProcessing,
            Action exitProcessing,
            Func<CancellationTokenSource, CancellationToken> replaceCts,
            Action<CancellationTokenSource> clearCts,
            Func<bool> isProcessing)
        {
            _ui = ui;
            _manager = manager;
            _uiHelper = uiHelper;
            _liveOutput = liveOutput;
            _isInactive = isInactive ?? (() => false);
            _tryEnterProcessing = tryEnterProcessing ?? (() => false);
            _exitProcessing = exitProcessing ?? (() => { });
            _replaceCts = replaceCts ??
                (cts => cts != null ? cts.Token : CancellationToken.None);
            _clearCts = clearCts ??
                (cts =>
                {
                    try { cts?.Dispose(); }
                    catch { }
                });
            _isProcessing = isProcessing ?? (() => false);
        }

        #region Revert Missing

        public async void ExecuteRevertAllMissing()
        {
            if (IsInactiveSafe())
                return;

            bool entered = false;
            try
            {
                entered = _tryEnterProcessing();
            }
            catch
            {
                entered = false;
            }

            if (!entered)
            {
                Log($"<color={SVNColors.Dim}>Another SVN operation is already running.</color>");
                return;
            }

            try
            {
                await RevertAllMissingAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log($"<color={SVNColors.Error}><b>[ABORTED]</b> Revert missing cancelled.</color>");
                SetCurrentFileText($"<color={SVNColors.Error}>Revert missing cancelled.</color>");
            }
            catch (Exception ex)
            {
                Log($"<color={SVNColors.Warning}>Revert Error:</color> {EscapeRichText(TruncateForLog(ex.Message, 1000))}");
                SetCurrentFileText($"<color={SVNColors.Error}>Revert missing failed.</color>");
            }
            finally
            {
                try { _exitProcessing(); }
                catch { }
            }
        }

        private async Task<bool> RevertAllMissingAsync()
        {
            if (!ValidateRoot(_manager?.WorkingDir, out string root))
            {
                Log($"<color={SVNColors.Warning}>Error:</color> Working directory is not set or does not exist.");
                return false;
            }

            var localCts = new CancellationTokenSource();
            CancellationToken token = ReplaceCtsSafe(localCts);

            try
            {
                Log("<b>[Revert]</b> Starting recovery of missing files...");
                SetCurrentFileText($"<color={SVNColors.Header}><b>[Revert]</b> Scanning for missing files...</color>");

                try
                {
                    if (_manager != null)
                        await _manager.CancelBackgroundTasksAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Log($"<color={SVNColors.Dim}>Background task cancellation warning: {EscapeRichText(TruncateForLog(ex.Message, 300))}</color>");
                }

                token.ThrowIfCancellationRequested();

                if (!EnsureManagerRootCurrent(root))
                    return false;

                string rawStatus = await SvnRunner.RunAsync(
                    new List<string> { "status" },
                    root,
                    false,
                    token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                var candidates = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int invalidCount = 0;
                int rootSkippedCount = 0;

                using (var reader = new StringReader(rawStatus ?? string.Empty))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        token.ThrowIfCancellationRequested();

                        if (line.Length <= 8 || line[0] != '!')
                            continue;

                        string rawPath = line.Substring(8).Trim();
                        if (string.IsNullOrWhiteSpace(rawPath))
                            continue;

                        if (!NormalizeTargetPath(root, rawPath, out string path))
                        {
                            invalidCount++;
                            continue;
                        }

                        if (path == ".")
                        {
                            rootSkippedCount++;
                            continue;
                        }

                        if (seen.Add(path))
                            candidates.Add(path);
                    }
                }

                candidates = candidates
                    .OrderBy(p => p.Count(c => c == '/'))
                    .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (invalidCount > 0)
                {
                    Log($"<color={SVNColors.Warning}>Warning: {invalidCount} missing path(s) outside the working copy were skipped.</color>");
                }

                if (rootSkippedCount > 0)
                {
                    Log($"<color={SVNColors.Warning}>Warning: the working copy root itself is missing and cannot be reverted from inside it.</color>");
                }

                if (candidates.Count == 0)
                {
                    Log($"<color={SVNColors.Success}>No missing files found.</color>");
                    SetCurrentFileText($"<color={SVNColors.Success}>No missing files found.</color>");
                    return invalidCount == 0 && rootSkippedCount == 0;
                }

                var targetsToRevert = new List<string>();
                int recreatedFileSkippedCount = 0;

                foreach (string path in candidates)
                {
                    // Plik, ktory znow istnieje, nie jest juz missing.
                    // Revert nadpisalby jego obecna zawartosc.
                    // Istniejacy folder zostawiamy: depth empty przywroci
                    // sam folder, a brakujace dzieci maja osobne targety.
                    if (IsExistingFile(root, path))
                    {
                        recreatedFileSkippedCount++;
                        continue;
                    }

                    targetsToRevert.Add(path);
                }

                if (recreatedFileSkippedCount > 0)
                {
                    Log($"<color={SVNColors.Warning}>Warning: {recreatedFileSkippedCount} missing file(s) reappeared on disk and were not reverted.</color>");
                }

                if (targetsToRevert.Count == 0)
                {
                    Log($"<color={SVNColors.Warning}>Nothing was reverted.</color>");
                    SetCurrentFileText($"<color={SVNColors.Warning}>Nothing was reverted.</color>");
                    await SafeRefreshStatusAsync().ConfigureAwait(false);
                    await RefreshStatusBarAsync().ConfigureAwait(false);
                    return false;
                }

                if (!EnsureManagerRootCurrent(root))
                    return false;

                Log($"Found {candidates.Count} missing item(s). Restoring {targetsToRevert.Count}...");
                SetCurrentFileText($"<color={SVNColors.Info}>[Revert] Restoring {targetsToRevert.Count} missing item(s)...</color>");

                var failures = new List<string>();
                string targetsFile = Path.Combine(
                    Path.GetTempPath(),
                    $"svn_revert_{Guid.NewGuid():N}.txt");

                try
                {
                    await WriteLinesTempFileAsync(targetsFile, targetsToRevert, token)
                        .ConfigureAwait(false);

                    try
                    {
                        await RunPreparationCommandLiveAsync(
                            new List<string>
                            {
                                "revert",
                                "--depth", "empty",
                                "--targets", targetsFile
                            },
                            root,
                            token,
                            "[Revert] Restoring").ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception batchEx)
                    {
                        Log($"<color={SVNColors.Warning}>Batch revert failed ({EscapeRichText(TruncateForLog(batchEx.Message, 500))}). Retrying item by item...</color>");
                        failures = await RevertIndividuallyAsync(
                            root,
                            targetsToRevert,
                            token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    TryDeleteFile(targetsFile);
                }

                if (failures.Count == 0 && recreatedFileSkippedCount == 0)
                {
                    Log($"<color={SVNColors.Success}><b>SUCCESS!</b> Missing files restored.</color>");
                    SetCurrentFileText($"<color={SVNColors.Success}>Missing files restored.</color>");
                }
                else
                {
                    Log($"<color={SVNColors.Warning}>Revert finished with {failures.Count} failure(s) and {recreatedFileSkippedCount} recreated file(s) skipped.</color>");

                    foreach (string failure in failures.Take(10))
                        Log($"  <color={SVNColors.Error}>{EscapeRichText(failure)}</color>");

                    if (failures.Count > 10)
                        Log($"<color={SVNColors.Dim}>... and {failures.Count - 10} more</color>");

                    SetCurrentFileText($"<color={SVNColors.Warning}>Revert finished with warnings.</color>");
                }

                await SafeRefreshStatusAsync().ConfigureAwait(false);
                await RefreshStatusBarAsync().ConfigureAwait(false);

                return failures.Count == 0;
            }
            finally
            {
                ClearCtsSafe(localCts);
            }
        }

        private async Task<List<string>> RevertIndividuallyAsync(
            string root,
            List<string> targets,
            CancellationToken token)
        {
            var failures = new List<string>();

            foreach (string target in targets)
            {
                token.ThrowIfCancellationRequested();

                if (IsExistingFile(root, target))
                {
                    failures.Add(target + " (recreated on disk)");
                    continue;
                }

                try
                {
                    await RunPreparationCommandLiveAsync(
                        new List<string>
                        {
                            "revert",
                            "--depth", "empty",
                            "--", target
                        },
                        root,
                        token,
                        "[Revert] Restoring").ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    failures.Add(target);
                }
            }

            return failures;
        }

        #endregion

        #region Preparation Steps

        public async Task<bool> CleanupWorkingCopy(
            string root,
            CancellationToken token,
            string stepLog = null)
        {
            string displayStep = !string.IsNullOrEmpty(stepLog)
                ? stepLog
                : "<b>[1/4]</b> Cleaning up database...";

            Log(displayStep);
            SetCurrentFileText(displayStep);

            if (!ValidateRoot(root, out string normalizedRoot))
            {
                Log($"<color={SVNColors.Error}>Cleanup failed: working directory is not set or does not exist. Commit aborted.</color>");
                SetCurrentFileText($"<color={SVNColors.Error}>Cleanup failed. Commit aborted.</color>");
                return false;
            }

            try
            {
                token.ThrowIfCancellationRequested();

                await SvnRunner.RunAsync(
                    new List<string> { "cleanup" },
                    normalizedRoot,
                    false,
                    token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                Log($"<color={SVNColors.Success}>Cleanup complete</color>");
                SetCurrentFileText($"<color={SVNColors.Success}>[1/4] Cleanup complete.</color>");
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log($"<color={SVNColors.Error}><b>[Error]</b> Cleanup failed ({EscapeRichText(TruncateForLog(ex.Message, 1000))}). Commit aborted.</color>");
                SetCurrentFileText($"<color={SVNColors.Error}>Cleanup failed. Commit aborted.</color>");
                return false;
            }
        }

        public async Task ScheduleMissingForDeletion(
            string root,
            IEnumerable<string> relativePaths,
            CancellationToken token,
            string stepLog = null)
        {
            if (!ValidateRoot(root, out string normalizedRoot))
                throw new ArgumentException("Working directory is not set or does not exist.", nameof(root));

            token.ThrowIfCancellationRequested();

            if (!string.IsNullOrEmpty(stepLog))
            {
                Log(stepLog);
                SetCurrentFileText(stepLog);
            }

            if (relativePaths == null)
            {
                Log($"<color={SVNColors.Success}>No missing files to delete.</color>");
                SetCurrentFileText($"<color={SVNColors.Success}>[2/4] No missing files to delete.</color>");
                return;
            }

            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int invalidCount = 0;
            int rootSkippedCount = 0;

            foreach (string rawPath in relativePaths)
            {
                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                if (!NormalizeTargetPath(normalizedRoot, rawPath, out string path))
                {
                    invalidCount++;
                    continue;
                }

                if (path == ".")
                {
                    rootSkippedCount++;
                    continue;
                }

                if (seen.Add(path))
                    candidates.Add(path);
            }

            var filteredDeletions = FilterNestedTargets(candidates, out int nestedCount);

            var deletionsToSchedule = new List<string>();
            int recreatedSkippedCount = 0;

            foreach (string path in filteredDeletions)
            {
                // Delete --force na pliku, ktory zdazyl wrocic na dysk,
                // skasowalby go naprawde. Taki target nie jest juz missing.
                if (PathExists(normalizedRoot, path))
                {
                    recreatedSkippedCount++;
                    continue;
                }

                deletionsToSchedule.Add(path);
            }

            if (invalidCount > 0)
                Log($"<color={SVNColors.Warning}>Warning: {invalidCount} missing path(s) outside the working copy were skipped.</color>");

            if (rootSkippedCount > 0)
                Log($"<color={SVNColors.Warning}>Warning: the working copy root cannot be scheduled for deletion.</color>");

            if (nestedCount > 0)
                Log($"<color={SVNColors.Dim}>{nestedCount} missing descendant(s) are covered by a missing parent folder.</color>");

            if (recreatedSkippedCount > 0)
                Log($"<color={SVNColors.Warning}>Warning: {recreatedSkippedCount} missing item(s) reappeared on disk and were not scheduled for deletion.</color>");

            if (deletionsToSchedule.Count == 0)
            {
                if (recreatedSkippedCount > 0 || invalidCount > 0 || rootSkippedCount > 0)
                {
                    Log($"<color={SVNColors.Warning}>No missing items were scheduled for deletion.</color>");
                    SetCurrentFileText($"<color={SVNColors.Warning}>[2/4] No missing items scheduled for deletion.</color>");
                }
                else
                {
                    Log($"<color={SVNColors.Success}>No missing files to delete.</color>");
                    SetCurrentFileText($"<color={SVNColors.Success}>[2/4] No missing files to delete.</color>");
                }

                return;
            }

            Log($"Marking {deletionsToSchedule.Count} missing item(s) as deleted...");
            SetCurrentFileText($"<color={SVNColors.Info}>[2/4] Scheduling {deletionsToSchedule.Count} missing item(s) for deletion...</color>");

            string targetsFile = Path.Combine(
                Path.GetTempPath(),
                $"svn_delete_{Guid.NewGuid():N}.txt");

            try
            {
                await WriteLinesTempFileAsync(targetsFile, deletionsToSchedule, token)
                    .ConfigureAwait(false);

                try
                {
                    await RunPreparationCommandLiveAsync(
                        new List<string>
                        {
                            "delete",
                            "--force",
                            "--targets", targetsFile
                        },
                        normalizedRoot,
                        token,
                        "[2/4] Scheduling deletion").ConfigureAwait(false);

                    SetCurrentFileText($"<color={SVNColors.Success}>[2/4] Scheduled {deletionsToSchedule.Count} missing item(s) for deletion.</color>");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception batchEx)
                {
                    Log($"<color={SVNColors.Warning}>Batch deletion scheduling failed ({EscapeRichText(TruncateForLog(batchEx.Message, 500))}). Checking what is still missing...</color>");

                    await RetryRemainingMissingDeletesAsync(
                        normalizedRoot,
                        deletionsToSchedule,
                        token,
                        batchEx).ConfigureAwait(false);
                }
            }
            finally
            {
                TryDeleteFile(targetsFile);
            }
        }

        private async Task RetryRemainingMissingDeletesAsync(
            string root,
            List<string> deletions,
            CancellationToken token,
            Exception batchException)
        {
            var stillMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var statusDict = await SvnRunner
                    .GetFullStatusDictionaryAsync(root, true, token)
                    .ConfigureAwait(false);

                foreach (var kv in statusDict)
                {
                    if (!IsMissingStatus(kv.Value.status))
                        continue;

                    if (NormalizeTargetPath(root, kv.Key, out string path) &&
                        path != ".")
                    {
                        stillMissing.Add(path);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception statusEx)
            {
                throw new InvalidOperationException(
                    $"Scheduling missing deletions failed: {batchException.Message} " +
                    $"Fresh status check also failed: {statusEx.Message}",
                    batchException);
            }

            var remaining = new List<string>();
            int recreatedCount = 0;

            foreach (string path in deletions)
            {
                if (!stillMissing.Contains(path))
                    continue;

                if (PathExists(root, path))
                {
                    recreatedCount++;
                    continue;
                }

                remaining.Add(path);
            }

            int alreadyScheduledCount =
                deletions.Count - remaining.Count - recreatedCount;

            if (alreadyScheduledCount > 0)
                Log($"<color={SVNColors.Dim}>{alreadyScheduledCount} missing item(s) were already scheduled by the batch command.</color>");

            if (recreatedCount > 0)
                Log($"<color={SVNColors.Warning}>Warning: {recreatedCount} missing item(s) reappeared on disk and were skipped.</color>");

            var failures = new List<string>();

            foreach (string path in remaining)
            {
                token.ThrowIfCancellationRequested();

                if (PathExists(root, path))
                    continue;

                try
                {
                    await RunPreparationCommandLiveAsync(
                        new List<string>
                        {
                            "delete",
                            "--force",
                            "--", path
                        },
                        root,
                        token,
                        "[2/4] Scheduling deletion").ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    failures.Add(path);
                }
            }

            if (failures.Count == 0)
            {
                Log($"<color={SVNColors.Success}>Missing items scheduled for deletion.</color>");
                SetCurrentFileText($"<color={SVNColors.Success}>[2/4] Missing items scheduled for deletion.</color>");
                return;
            }

            Log($"<color={SVNColors.Warning}>Warning: {failures.Count} missing item(s) could not be scheduled for deletion and will be skipped by the commit.</color>");

            foreach (string failure in failures.Take(10))
                Log($"  <color={SVNColors.Error}>{EscapeRichText(failure)}</color>");

            if (failures.Count > 10)
                Log($"<color={SVNColors.Dim}>... and {failures.Count - 10} more</color>");

            SetCurrentFileText($"<color={SVNColors.Warning}>[2/4] Some missing items could not be scheduled for deletion.</color>");
        }

        public async Task RunPreparationCommandLiveAsync(
            string command,
            string root,
            CancellationToken token,
            string stageLabel)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("SVN command is empty.", nameof(command));

            if (!ValidateRoot(root, out string normalizedRoot))
                throw new ArgumentException("Working directory is not set or does not exist.", nameof(root));

            token.ThrowIfCancellationRequested();

            var state = new PreparationLiveState();

            await SvnRunner.RunLiveAsync(
                command,
                normalizedRoot,
                CreatePreparationCallback(stageLabel, state),
                token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            FlushPreparationDisplay(state);
        }

        private async Task RunPreparationCommandLiveAsync(
            IEnumerable<string> args,
            string root,
            CancellationToken token,
            string stageLabel)
        {
            if (args == null)
                throw new ArgumentNullException(nameof(args));

            var argList = new List<string>(args);
            if (argList.Count == 0)
                throw new ArgumentException("SVN command is empty.", nameof(args));

            if (!ValidateRoot(root, out string normalizedRoot))
                throw new ArgumentException("Working directory is not set or does not exist.", nameof(root));

            token.ThrowIfCancellationRequested();

            var state = new PreparationLiveState();

            await SvnRunner.RunLiveAsync(
                argList,
                normalizedRoot,
                CreatePreparationCallback(stageLabel, state),
                token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            FlushPreparationDisplay(state);
        }

        private Action<string> CreatePreparationCallback(
            string stageLabel,
            PreparationLiveState state)
        {
            string safeStage = string.IsNullOrWhiteSpace(stageLabel)
                ? "Preparing"
                : stageLabel.Trim();

            return line =>
            {
                if (string.IsNullOrWhiteSpace(line) || IsInactiveSafe())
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
                    {
                        string errorText = entry
                            .Substring("[SVN ERROR]".Length)
                            .Trim();

                        if (string.IsNullOrWhiteSpace(errorText))
                            continue;

                        string errorDisplay =
                            $"<color={SVNColors.Warning}>{EscapeRichText(safeStage)}: {EscapeRichText(TruncateForLog(errorText, 300))}</color>";

                        state.LastDisplay = errorDisplay;
                        state.LastShownDisplay = errorDisplay;
                        SetCurrentFileText(errorDisplay);
                        continue;
                    }

                    if (!TryParsePreparationAction(entry, out string action, out string path))
                        continue;

                    string display =
                        $"<color={SVNColors.Info}>{EscapeRichText(safeStage)}: {EscapeRichText(path)}</color>";

                    state.LastDisplay = display;

                    long nowMs = PreparationClock.ElapsedMilliseconds;
                    long lastMs = Interlocked.Read(ref _lastPreparationUiTick);
                    if (nowMs - lastMs < CommitUiThrottleMs)
                        continue;

                    if (Interlocked.CompareExchange(
                            ref _lastPreparationUiTick,
                            nowMs,
                            lastMs) != lastMs)
                    {
                        continue;
                    }

                    state.LastShownDisplay = display;
                    SetCurrentFileText(display);
                }
            };
        }

        private void FlushPreparationDisplay(PreparationLiveState state)
        {
            if (state == null ||
                string.IsNullOrEmpty(state.LastDisplay) ||
                string.Equals(
                    state.LastDisplay,
                    state.LastShownDisplay,
                    StringComparison.Ordinal))
            {
                return;
            }

            state.LastShownDisplay = state.LastDisplay;
            SetCurrentFileText(state.LastDisplay);
        }

        private static bool TryParsePreparationAction(
            string entry,
            out string action,
            out string path)
        {
            action = null;
            path = null;

            if (string.IsNullOrWhiteSpace(entry))
                return false;

            if (entry.Length > 2 &&
                (entry[0] == 'A' || entry[0] == 'D') &&
                char.IsWhiteSpace(entry[1]))
            {
                action = entry[0].ToString();
                path = entry.Substring(2).Trim();
                return path.Length > 0;
            }

            if (entry.StartsWith("Adding", StringComparison.OrdinalIgnoreCase) &&
                entry.Length > 6 &&
                char.IsWhiteSpace(entry[6]))
            {
                action = "A";
                path = StripBinaryMarker(entry.Substring(6).Trim());
                return path.Length > 0;
            }

            if (entry.StartsWith("Deleting", StringComparison.OrdinalIgnoreCase) &&
                entry.Length > 8 &&
                char.IsWhiteSpace(entry[8]))
            {
                action = "D";
                path = StripBinaryMarker(entry.Substring(8).Trim());
                return path.Length > 0;
            }

            return false;
        }

        private static string StripBinaryMarker(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string trimmed = path.Trim();
            if (trimmed.StartsWith("(bin)", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring("(bin)".Length).Trim();

            return trimmed;
        }

        #endregion

        #region Commit Execution

        public async Task<string> CommitTargetsLiveAsync(
            string root,
            IEnumerable<string> targets,
            string msgFilePath,
            CancellationToken token,
            int fileCount = 0)
        {
            if (!ValidateRoot(root, out string normalizedRoot))
                throw new ArgumentException("Working directory is not set or does not exist.", nameof(root));

            if (targets == null)
                throw new ArgumentNullException(nameof(targets));

            if (string.IsNullOrWhiteSpace(msgFilePath))
                throw new ArgumentException("Commit message file path is empty.", nameof(msgFilePath));

            if (!File.Exists(msgFilePath))
                throw new FileNotFoundException("Commit message file was not found.", msgFilePath);

            token.ThrowIfCancellationRequested();

            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int invalidCount = 0;

            foreach (string rawTarget in targets)
            {
                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(rawTarget))
                    continue;

                if (!NormalizeTargetPath(normalizedRoot, rawTarget, out string path))
                {
                    invalidCount++;
                    continue;
                }

                if (seen.Add(path))
                    list.Add(path);
            }

            if (invalidCount > 0)
            {
                throw new ArgumentException(
                    $"Commit target list contains {invalidCount} invalid or outside-working-copy path(s). Commit aborted before sending anything.",
                    nameof(targets));
            }

            if (list.Count == 0)
            {
                Log($"<color={SVNColors.Warning}>No valid commit targets.</color>");
                SetCurrentFileText($"<color={SVNColors.Warning}>No valid commit targets.</color>");
                return string.Empty;
            }

            try { _liveOutput?.SetRoot(normalizedRoot); }
            catch { }

            // Progress liczy jawne targety depth empty, bo tyle linii
            // Sending/Adding/Deleting/Replacing wypisze svn.
            try { _liveOutput?.SetProgressCounters(0, list.Count); }
            catch { }

            Log($"<b>[4/4]</b> Sending {list.Count} target(s) to server...");
            SetCurrentFileText($"<color={SVNColors.Header}><b>[4/4]</b> Sending {list.Count} target(s) to server...</color>");

            string targetsFile = Path.Combine(
                Path.GetTempPath(),
                $"svn_targets_{Guid.NewGuid():N}.txt");

            try
            {
                await WriteLinesTempFileAsync(targetsFile, list, token)
                    .ConfigureAwait(false);

                var args = new List<string>
                {
                    "commit",
                    "--depth", "empty",
                    "--no-unlock",
                    "--targets", targetsFile,
                    "-F", msgFilePath,
                    "--non-interactive"
                };

                SetCurrentFileText($"<color={SVNColors.Info}>[4/4] Waiting for SVN commit response...</color>");

                return await RunCommitProcessArgsAsync(
                    args,
                    normalizedRoot,
                    token).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteFile(targetsFile);
            }
        }

        public async Task<string> RunCommitProcessAsync(
            string command,
            string root,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("SVN command is empty.", nameof(command));

            if (!ValidateRoot(root, out string normalizedRoot))
                throw new ArgumentException("Working directory is not set or does not exist.", nameof(root));

            token.ThrowIfCancellationRequested();

            return await RunCommitProcessCoreAsync(
                callback => SvnRunner.RunLiveAsync(
                    command,
                    normalizedRoot,
                    callback,
                    token),
                token,
                IsCommitCommand(command)).ConfigureAwait(false);
        }

        private async Task<string> RunCommitProcessArgsAsync(
            List<string> args,
            string root,
            CancellationToken token)
        {
            if (args == null || args.Count == 0)
                throw new ArgumentException("SVN command is empty.", nameof(args));

            if (!ValidateRoot(root, out string normalizedRoot))
                throw new ArgumentException("Working directory is not set or does not exist.", nameof(root));

            token.ThrowIfCancellationRequested();

            var argList = new List<string>(args);

            return await RunCommitProcessCoreAsync(
                callback => SvnRunner.RunLiveAsync(
                    argList,
                    normalizedRoot,
                    callback,
                    token),
                token,
                true).ConfigureAwait(false);
        }

        private async Task<string> RunCommitProcessCoreAsync(
            Func<Action<string>, Task<string>> runner,
            CancellationToken token,
            bool isCommitCommand)
        {
            var state = new CommitLiveState();

            await runner(CreateCommitCallback(state)).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (state.Revision != null)
                return $"Committed revision {state.Revision}";

            if (isCommitCommand)
            {
                Log($"<color={SVNColors.Dim}>SVN finished without a committed revision. No changes were committed.</color>");
            }

            return "Committed successfully.";
        }

        private Action<string> CreateCommitCallback(CommitLiveState state)
        {
            return line =>
            {
                if (string.IsNullOrWhiteSpace(line))
                    return;

                string[] segments = line.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries);

                foreach (string segment in segments)
                {
                    var match = CommittedRevisionRegex.Match(segment);
                    if (match.Success)
                        state.Revision = match.Groups[1].Value;

                    if (IsInactiveSafe())
                        continue;

                    try { _liveOutput?.ProcessLine(segment); }
                    catch { }
                }
            };
        }

        private static bool IsCommitCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
                return false;

            string trimmed = command.TrimStart();

            return string.Equals(trimmed, "commit", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(trimmed, "ci", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("commit ", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("commit\t", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("ci ", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("ci\t", StringComparison.OrdinalIgnoreCase);
        }

        public void RunPostCancelCleanup(string root)
        {
            if (IsInactiveSafe() || !ValidateRoot(root, out string normalizedRoot))
                return;

            if (Interlocked.CompareExchange(
                    ref _postCancelCleanupRunning,
                    1,
                    0) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(500, CancellationToken.None)
                        .ConfigureAwait(false);

                    if (IsInactiveSafe())
                        return;

                    // Nie rob cleanup, jesli nowa operacja juz ruszyla.
                    // Jej wlasny cleanup na starcie to zalatwi.
                    if (IsProcessingSafe())
                        return;

                    const int maxAttempts = 2;

                    for (int attempt = 1; attempt <= maxAttempts; attempt++)
                    {
                        if (IsInactiveSafe() || IsProcessingSafe())
                            return;

                        using (var timeoutCts =
                               new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                        {
                            try
                            {
                                await SvnRunner.RunAsync(
                                    new List<string> { "cleanup" },
                                    normalizedRoot,
                                    false,
                                    timeoutCts.Token).ConfigureAwait(false);

                                Log($"<color={SVNColors.Success}><b>[ABORTED]</b> Working copy cleaned up - ready for retry.</color>");
                                return;
                            }
                            catch (OperationCanceledException)
                                when (timeoutCts.IsCancellationRequested &&
                                      attempt < maxAttempts)
                            {
                                await Task.Delay(600, CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                                when (timeoutCts.IsCancellationRequested)
                            {
                                Log($"<color={SVNColors.Warning}>Post-cancel cleanup timed out. Run cleanup before retrying if SVN reports a locked working copy.</color>");
                                return;
                            }
                            catch (Exception ex)
                                when (attempt < maxAttempts &&
                                      IsLockBusyError(ex.Message))
                            {
                                await Task.Delay(600, CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                Log($"<color={SVNColors.Warning}>Post-cancel cleanup failed: {EscapeRichText(TruncateForLog(ex.Message, 500))}</color>");
                                return;
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                    {
                        SVNLogBridge.LogErrorToOutput(
                            $"[Commit] Post-cancel cleanup failed: {ex.Message}");
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _postCancelCleanupRunning, 0);
                }
            });
        }

        #endregion

        #region Temp Files

        public async Task WriteTextTempFileAsync(
            string path,
            string content,
            CancellationToken token)
        {
            ValidateTempPath(path);
            string snapshot = content ?? string.Empty;

            const int maxAttempts = 3;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    await Task.Run(() =>
                    {
                        EnsureParentDirectory(path);

                        using (var fs = new FileStream(
                                   path,
                                   FileMode.Create,
                                   FileAccess.Write,
                                   FileShare.Read))
                        using (var writer = new StreamWriter(
                                   fs,
                                   new UTF8Encoding(false)))
                        {
                            writer.Write(snapshot);
                            writer.Flush();
                        }
                    }, token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    return;
                }
                catch (Exception ex)
                    when (attempt < maxAttempts &&
                          !token.IsCancellationRequested &&
                          (ex is IOException ||
                           ex is UnauthorizedAccessException))
                {
                    await Task.Delay(120 * attempt, token)
                        .ConfigureAwait(false);
                }
            }
        }

        public async Task WriteLinesTempFileAsync(
            string path,
            IEnumerable<string> lines,
            CancellationToken token)
        {
            ValidateTempPath(path);

            if (lines == null)
                throw new ArgumentNullException(nameof(lines));

            var snapshot = lines.ToList();

            for (int i = 0; i < snapshot.Count; i++)
            {
                string line = snapshot[i];

                if (line == null)
                {
                    throw new ArgumentException(
                        "Temp file lines cannot contain null entries.",
                        nameof(lines));
                }

                if (line.IndexOf('\r') >= 0 || line.IndexOf('\n') >= 0)
                {
                    throw new ArgumentException(
                        "Temp file lines cannot contain line breaks. A broken target path would be read by SVN as two targets.",
                        nameof(lines));
                }
            }

            const int maxAttempts = 3;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    await Task.Run(() =>
                    {
                        EnsureParentDirectory(path);

                        using (var fs = new FileStream(
                                   path,
                                   FileMode.Create,
                                   FileAccess.Write,
                                   FileShare.Read))
                        using (var writer = new StreamWriter(
                                   fs,
                                   new UTF8Encoding(false)))
                        {
                            writer.NewLine = "\r\n";

                            for (int i = 0; i < snapshot.Count; i++)
                                writer.WriteLine(snapshot[i]);

                            writer.Flush();
                        }
                    }, token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();
                    return;
                }
                catch (Exception ex)
                    when (attempt < maxAttempts &&
                          !token.IsCancellationRequested &&
                          (ex is IOException ||
                           ex is UnauthorizedAccessException))
                {
                    await Task.Delay(120 * attempt, token)
                        .ConfigureAwait(false);
                }
            }
        }

        private static void ValidateTempPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Temp file path is empty.", nameof(path));
        }

        private static void EnsureParentDirectory(string path)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);
        }

        #endregion

        #region After Commit

        public void FinalizeSuccessfulCommit()
        {
            try
            {
                SVNStatus.ClearLockCache();
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogWarning(
                        $"[Commit] Clearing lock cache failed: {ex.Message}");
                }
            }

            // Celowo bez ClearTreeAndCache: refresh ma zachowac
            // zaznaczenie i rozwinięcie folderow z obecnego drzewa.
            try
            {
                if (_manager != null)
                    _manager.DiskChangesDetected = true;
            }
            catch { }

            try
            {
                _uiHelper?.PostSafe(() =>
                {
                    if (_ui?.CommitMessageInput != null)
                        _ui.CommitMessageInput.text = string.Empty;
                });
            }
            catch { }
        }

        public async Task SafeRefreshStatusAsync()
        {
            if (IsInactiveSafe() ||
                SVNLogBridge.IsShuttingDown ||
                _manager == null ||
                !ValidateRoot(_manager.WorkingDir, out _))
            {
                return;
            }

            var statusModule = GetModuleSafe<SVNStatus>();

            if (statusModule != null)
            {
                try
                {
                    // Bez czyszczenia drzewa przed refresh:
                    // ExecuteRefreshWithAutoExpand sam przechwytuje
                    // zaznaczenie i rozwinięte foldery.
                    await statusModule
                        .ExecuteRefreshWithAutoExpand(force: true)
                        .ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!IsInactiveSafe() && !SVNLogBridge.IsShuttingDown)
                    {
                        SVNLogBridge.LogError(
                            $"[Commit] ExecuteRefreshWithAutoExpand failed: {ex.Message} - fallback to RefreshStatus");
                    }
                }
            }

            try
            {
                await _manager.RefreshStatus(force: true)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsInactiveSafe() && !SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogError(
                        $"[Commit] Background refresh failed: {ex.Message}");
                }
            }
        }

        public async Task RefreshStatusBarAsync()
        {
            if (IsInactiveSafe() ||
                SVNLogBridge.IsShuttingDown ||
                _manager == null ||
                !ValidateRoot(_manager.WorkingDir, out _))
            {
                return;
            }

            var bar = GetModuleSafe<SVNBar>();
            if (bar == null)
                return;

            try
            {
                await bar.RefreshNowAsync(
                    forceRemoteCheck: true,
                    isRefreshing: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogWarning(
                        $"[Commit] Status bar refresh failed: {ex.Message}");
                }
            }
        }

        #endregion

        #region Helpers

        private void Log(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            try { _uiHelper?.Log(message); }
            catch { }
        }

        private void SetCurrentFileText(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            try { _uiHelper?.SetCommitCurrentFileText(message); }
            catch { }
        }

        private bool IsInactiveSafe()
        {
            try { return _isInactive(); }
            catch { return true; }
        }

        private bool IsProcessingSafe()
        {
            try { return _isProcessing(); }
            catch { return false; }
        }

        private CancellationToken ReplaceCtsSafe(
            CancellationTokenSource localCts)
        {
            try
            {
                return _replaceCts(localCts);
            }
            catch
            {
                return localCts != null
                    ? localCts.Token
                    : CancellationToken.None;
            }
        }

        private void ClearCtsSafe(CancellationTokenSource localCts)
        {
            if (localCts == null)
                return;

            try
            {
                _clearCts(localCts);
            }
            catch
            {
                try { localCts.Dispose(); }
                catch { }
            }
        }

        private T GetModuleSafe<T>() where T : SVNBase
        {
            try
            {
                return _manager?.GetModule<T>();
            }
            catch
            {
                return null;
            }
        }

        private bool EnsureManagerRootCurrent(string root)
        {
            string currentRoot = NormalizeRootLocal(_manager?.WorkingDir);

            if (string.Equals(
                    root,
                    currentRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Log($"<color={SVNColors.Error}>Working directory changed during the operation. Aborted.</color>");
            SetCurrentFileText($"<color={SVNColors.Error}>Working directory changed. Aborted.</color>");
            return false;
        }

        private static bool ValidateRoot(string root, out string normalizedRoot)
        {
            normalizedRoot = NormalizeRootLocal(root);

            if (string.IsNullOrWhiteSpace(normalizedRoot))
                return false;

            try
            {
                string native = normalizedRoot.Replace(
                    '/',
                    Path.DirectorySeparatorChar);

                return Directory.Exists(native);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeRootLocal(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return string.Empty;

            string normalized = root.Trim().Replace('\\', '/');

            // Samo "C:" to katalog biezacy dysku, nie root working copy.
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
                // Zostaw znormalizowana forme tekstowa.
            }

            if (normalized.Length > 3)
                normalized = normalized.TrimEnd('/');

            return normalized;
        }

        private static bool NormalizeTargetPath(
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

            if (string.Equals(
                    path,
                    ".svn-root",
                    StringComparison.OrdinalIgnoreCase))
            {
                normalized = ".";
                return true;
            }

            if (path.StartsWith(
                    ".svn-root/",
                    StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(".svn-root/".Length);
            }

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

        private static List<string> FilterNestedTargets(
            List<string> paths,
            out int nestedCount)
        {
            nestedCount = 0;

            var sorted = (paths ?? new List<string>())
                .OrderBy(p => p.Count(c => c == '/'))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var filtered = new List<string>();
            var filteredSet =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string path in sorted)
            {
                if (HasAncestorInSet(path, filteredSet))
                {
                    nestedCount++;
                    continue;
                }

                filtered.Add(path);
                filteredSet.Add(path);
            }

            return filtered;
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

            foreach (string ancestor in GetAncestorPaths(path))
            {
                if (ancestorSet.Contains(ancestor))
                    return true;
            }

            return false;
        }

        private static List<string> GetAncestorPaths(string path)
        {
            var result = new List<string>();

            if (string.IsNullOrWhiteSpace(path) || path == ".")
                return result;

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

        private static bool PathExists(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string fullNative = ResolvePhysicalPath(root, path);

            return !string.IsNullOrWhiteSpace(fullNative) &&
                   (File.Exists(fullNative) ||
                    Directory.Exists(fullNative));
        }

        private static bool IsExistingFile(string root, string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string fullNative = ResolvePhysicalPath(root, path);

            return !string.IsNullOrWhiteSpace(fullNative) &&
                   File.Exists(fullNative);
        }

        private static bool IsMissingStatus(string status)
        {
            if (string.IsNullOrEmpty(status) ||
                status.IndexOf('!') < 0)
            {
                return false;
            }

            foreach (char c in status)
            {
                if ("MADRC~".IndexOf(c) >= 0)
                    return false;
            }

            return true;
        }

        private static bool IsLockBusyError(string message)
        {
            return !string.IsNullOrEmpty(message) &&
                   (message.IndexOf(
                        "locked",
                        StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf(
                        "busy",
                        StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf(
                        "E155004",
                        StringComparison.OrdinalIgnoreCase) >= 0 ||
                    message.IndexOf(
                        "E155037",
                        StringComparison.OrdinalIgnoreCase) >= 0);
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

        private sealed class PreparationLiveState
        {
            public string LastDisplay;
            public string LastShownDisplay;
        }

        private sealed class CommitLiveState
        {
            public string Revision;
        }

        #endregion
    }
}