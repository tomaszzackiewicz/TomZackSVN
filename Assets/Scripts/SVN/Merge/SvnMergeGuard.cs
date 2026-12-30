using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Safety gates shared by merge operations:
    /// ancestry (no bypass), anchor pending-changes check and
    /// cancellation cleanup limited to the operation anchor.
    /// </summary>
    internal static class SvnMergeGuard
    {
        internal static async Task<bool> EnsureAncestryAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceRepoPath,
            string tag,
            CancellationToken token)
        {
            string safeTag = string.IsNullOrWhiteSpace(tag) ? "Merge" : tag.Trim();

            if (merge == null || ctx == null || ctx.Paths == null)
            {
                merge?.LogErrorLocal(
                    $"[{safeTag}][Ancestry] Merge context/path settings are missing.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(ctx.OpDir) ||
                !Directory.Exists(ctx.OpDir))
            {
                merge.LogErrorLocal(
                    $"[{safeTag}][Ancestry] Operation directory is unavailable: '{ctx.OpDir}'.");
                return false;
            }

            SvnAncestryReport report = await SvnAncestryGate.ValidateAsync(
                ctx.OpDir,
                ctx.Paths,
                sourceRepoPath,
                token).ConfigureAwait(false);

            if (report == null)
            {
                merge.LogErrorLocal(
                    $"[{safeTag}][Ancestry] Ancestry validation returned no report.");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(report.OperationDir) &&
                Directory.Exists(report.OperationDir) &&
                !PathsEqual(report.OperationDir, ctx.OpDir))
            {
                ctx.OpDir = report.OperationDir.Trim();
                merge._mergeOperationDir = ctx.OpDir;
            }

            if (!string.IsNullOrWhiteSpace(report.SourceRepoPath))
                ctx.SourceRepoPath = report.SourceRepoPath;

            if (!string.IsNullOrWhiteSpace(report.SourceUrl))
                ctx.SourceUrl = report.SourceUrl;

            // No Info spam in Unity console. Full report stays available
            // in the Validate panel; here only warnings/errors matter.
            foreach (string warning in report.Warnings)
                merge.LogWarning($"[{safeTag}][Ancestry] {warning}");

            if (report.Ok)
                return true;

            foreach (string error in report.Errors)
                merge.LogErrorLocal($"[{safeTag}][Ancestry] {error}");

            merge.LogWarning(
                $"[{safeTag}] Check Settings > Path Settings:\n" +
                $"  Repo root : {ctx.RepoRoot}\n" +
                $"  WC anchor : '{ctx.Paths.WcAnchorLocalPath}'\n" +
                $"  Layout    : trunk='{ctx.Paths.TrunkPath}', branches='{ctx.Paths.BranchesPath}', tags='{ctx.Paths.TagsPath}'\n" +
                $"  Source    : {sourceRepoPath}");

            merge.LogErrorLocal(
                $"[{safeTag}] Aborted. There is no 'ignore ancestry' bypass — fix the paths instead of skipping the check.");

            return false;
        }

        internal static void LogAncestryFailure(SVNMerge merge, string tag, Exception ex)
        {
            if (merge == null)
                return;

            string safeTag = string.IsNullOrWhiteSpace(tag) ? "Merge" : tag.Trim();

            if (ex is OperationCanceledException)
            {
                merge.LogWarning($"[{safeTag}] Cancelled.");
                return;
            }

            string message = string.IsNullOrWhiteSpace(ex?.Message)
                ? "Unknown ancestry error."
                : ex.Message;

            merge.LogErrorLocal($"[{safeTag}] E195012 / ancestry: {message}");
            merge.LogWarning(
                $"[{safeTag}] This is a path configuration error, not something to bypass:\n" +
                "  1) WC anchor must point to the branch root (not repo root or 'branches' container)\n" +
                "  2) Source must share history with the WC (svn copy, not svn add)\n" +
                "  3) Fix Settings > Path Settings and run again.");
        }

        internal static async Task<bool> HasPendingChangesAsync(
            string operationDir,
            CancellationToken token)
        {
            return await CountPendingChangesAsync(operationDir, token)
                .ConfigureAwait(false) > 0;
        }

        internal static async Task<bool> HasPendingChangesAsync(
            SVNMerge merge,
            string operationDir,
            CancellationToken token)
        {
            int pending = await CountPendingChangesAsync(operationDir, token)
                .ConfigureAwait(false);

            if (pending == int.MaxValue)
            {
                merge?.LogWarning(
                    "[Pending] Could not read anchor status; treating it as pending changes.");
            }
            else
            {
                merge?.LogInfo(
                    $"[Pending] {pending} pending change(s) in anchor.");
            }

            return pending > 0;
        }

        /// <summary>
        /// Pending count for the operation anchor only.
        /// -q suppresses unversioned items, so output stays small even
        /// in a huge WC. Untracked/ignored/external do not count.
        /// Returns int.MaxValue when status cannot be read (fail closed).
        /// </summary>
        internal static async Task<int> CountPendingChangesAsync(
            string operationDir,
            CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(operationDir) ||
                !Directory.Exists(operationDir))
            {
                return int.MaxValue;
            }

            try
            {
                string status = await SvnRunner.RunAsync(
                        "status --depth=infinity -q --non-interactive",
                        operationDir.Trim(),
                        false,
                        token)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(status))
                    return 0;

                int pending = 0;

                foreach (string line in status.Split(
                             new[] { '\r', '\n' },
                             StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("Performing status on external item", StringComparison.Ordinal))
                        continue;

                    if (line.StartsWith("Status against revision", StringComparison.Ordinal))
                        continue;

                    if (line.StartsWith("Summary of conflicts", StringComparison.OrdinalIgnoreCase))
                        return int.MaxValue;

                    if (line.TrimStart().StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                        return int.MaxValue;

                    // SVN status columns:
                    // 0 text, 1 properties, 2 WC locked, 3 history,
                    // 4 switched, 5 repository lock, 6 tree conflict.
                    if (line.Length < 7)
                        return int.MaxValue;

                    char c0 = line[0];
                    char c1 = line[1];

                    if ((c0 == 'X' || c0 == 'I' || c0 == '?') &&
                        c1 == ' ' &&
                        line[6] != 'C')
                    {
                        continue;
                    }

                    if (c0 != ' ' || c1 != ' ' || line[6] == 'C')
                        pending++;
                }

                return pending;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return int.MaxValue;
            }
        }

        internal static Task SafeCleanupAfterCancelAsync(
            SVNMerge merge,
            string operationDir)
        {
            return SafeCleanupAfterCancelAsync(
                merge, operationDir, null, null);
        }

        /// <summary>
        /// Cleanup after cancellation. Reverts only a verified branch-root
        /// anchor, never the whole container checkout. When the session
        /// knows the original repo path, a switched anchor is not reverted.
        /// </summary>
        internal static async Task SafeCleanupAfterCancelAsync(
            SVNMerge merge,
            string operationDir,
            SvnPathSettings paths,
            string expectedRepoPath)
        {
            if (merge == null)
                return;

            if (string.IsNullOrWhiteSpace(operationDir) ||
                !Directory.Exists(operationDir))
            {
                merge.LogWarning("[SafeCleanup] Operation directory is unavailable.");
                return;
            }

            operationDir = operationDir.Trim();

            try
            {
                // Verify before any revert/cleanup: container = abort.
                try
                {
                    using (var verifyCts =
                           new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    {
                        if (paths == null)
                        {
                            string workingDir = merge.SVNManager?.WorkingDir;

                            if (!string.IsNullOrWhiteSpace(workingDir))
                            {
                                paths = await SvnPathSettings
                                    .LoadForAsync(workingDir, verifyCts.Token)
                                    .ConfigureAwait(false);
                            }
                        }

                        SvnWcInfo wc = await SvnWcInfo
                            .ReadAsync(operationDir, verifyCts.Token)
                            .ConfigureAwait(false);

                        if (paths == null || wc == null ||
                            wc.IsContainerCheckout(paths) ||
                            IsDescendantOfTrunk(wc.RepoPath, paths))
                        {
                            merge.LogErrorLocal(
                                "[SafeCleanup] Aborted: operation directory is not " +
                                "a branch root ('" +
                                (wc?.RelativeUrl ?? "unknown") + "', " +
                                operationDir + "). Nothing was reverted.");
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(expectedRepoPath) &&
                            !string.Equals(
                                wc.RepoPath,
                                expectedRepoPath.Trim().Trim('/'),
                                StringComparison.Ordinal))
                        {
                            merge.LogErrorLocal(
                                "[SafeCleanup] Aborted: anchor repo path changed " +
                                $"from '{expectedRepoPath}' to '{wc.RepoPath}'. " +
                                "Nothing was reverted.");
                            return;
                        }
                    }
                }
                catch (Exception verifyEx)
                {
                    merge.LogErrorLocal(
                        "[SafeCleanup] Aborted: could not verify WC anchor: " +
                        verifyEx.Message + " Nothing was reverted.");
                    return;
                }

                if (merge._hadLocalChangesBeforeMerge)
                {
                    merge.LogWarning(
                        "[SafeCleanup] Local changes existed before merge; " +
                        "automatic revert skipped.");

                    await RunCleanupAsync(merge, operationDir).ConfigureAwait(false);
                    return;
                }

                if (!merge._mergeCommandStarted)
                {
                    await RunCleanupAsync(merge, operationDir).ConfigureAwait(false);
                    return;
                }

                merge.LogWarning("[SafeCleanup] Reverting unfinished merge changes in anchor...");

                await RunCheckedCommandAsync(
                        merge,
                        "revert --depth=infinity --non-interactive .",
                        operationDir,
                        TimeSpan.FromSeconds(120),
                        "Revert")
                    .ConfigureAwait(false);

                await RunCleanupAsync(merge, operationDir).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                merge.LogWarning($"[SafeCleanup] {ex.Message}");
            }
            finally
            {
                merge._mergeCommandStarted = false;
                merge._hadLocalChangesBeforeMerge = false;
                merge._obstructionsJustDeleted = false;
            }
        }

        private static async Task RunCleanupAsync(SVNMerge merge, string operationDir)
        {
            await RunCheckedCommandAsync(
                    merge,
                    "cleanup",
                    operationDir,
                    TimeSpan.FromSeconds(60),
                    "Cleanup")
                .ConfigureAwait(false);
        }

        private static async Task<bool> RunCheckedCommandAsync(
            SVNMerge merge,
            string command,
            string operationDir,
            TimeSpan timeout,
            string label)
        {
            try
            {
                using (var cts = new CancellationTokenSource(timeout))
                {
                    string output = await SvnRunner.RunAsync(
                            command,
                            operationDir,
                            true,
                            cts.Token)
                        .ConfigureAwait(false);

                    string svnError = ExtractSvnError(output);

                    if (!string.IsNullOrEmpty(svnError))
                    {
                        merge.LogWarning(
                            $"[SafeCleanup] {label} failed: {svnError}");
                        return false;
                    }

                    return true;
                }
            }
            catch (Exception ex)
            {
                merge.LogWarning($"[SafeCleanup] {label} failed: {ex.Message}");
                return false;
            }
        }

        private static bool IsDescendantOfTrunk(
            string repoPath,
            SvnPathSettings paths)
        {
            return !string.IsNullOrEmpty(paths?.TrunkRepoPath) &&
                   !string.IsNullOrEmpty(repoPath) &&
                   repoPath.StartsWith(
                       paths.TrunkRepoPath + "/",
                       StringComparison.Ordinal);
        }

        private static bool PathsEqual(string a, string b)
        {
            StringComparison comparison =
                Path.DirectorySeparatorChar == '\\'
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

            return string.Equals(
                (a ?? string.Empty).Trim().Replace('\\', '/').TrimEnd('/'),
                (b ?? string.Empty).Trim().Replace('\\', '/').TrimEnd('/'),
                comparison);
        }

        private static string ExtractSvnError(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            foreach (string line in output.Split(
                         new[] { '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                int index = trimmed.IndexOf("svn: E", StringComparison.OrdinalIgnoreCase);

                if (index >= 0)
                    return trimmed.Substring(index);
            }

            return string.Empty;
        }
    }
}