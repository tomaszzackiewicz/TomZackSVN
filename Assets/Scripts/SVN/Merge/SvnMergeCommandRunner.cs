using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// SVN command execution helpers: heartbeat for long commands,
    /// checked update, merge command builders, result processing
    /// and SVN error classification.
    /// </summary>
    internal static class SvnMergeCommandRunner
    {
        internal static async Task<string> RunWithHeartbeatAsync(
            SVNMerge merge,
            string command,
            string workingDirectory,
            bool logErrors,
            CancellationToken token,
            string context)
        {
            if (merge == null)
                throw new ArgumentNullException(nameof(merge));

            if (string.IsNullOrWhiteSpace(command))
                throw new ArgumentException("SVN command is empty.", nameof(command));

            if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                throw new ArgumentException(
                    "SVN working directory is empty.",
                    nameof(workingDirectory));
            }

            string safeContext = string.IsNullOrWhiteSpace(context)
                ? "SVN"
                : context.Trim();

            using (CancellationTokenSource heartbeatCts =
                   CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                Task heartbeatTask = RunHeartbeatLoopAsync(
                    merge,
                    heartbeatCts.Token,
                    safeContext);

                try
                {
                    return await SvnRunner.RunAsync(
                            command.Trim(),
                            workingDirectory.Trim(),
                            logErrors,
                            token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    heartbeatCts.Cancel();

                    try
                    {
                        await heartbeatTask.ConfigureAwait(false);
                    }
                    catch
                    {
                        // Heartbeat is diagnostics only. It must never mask
                        // the command result or the command exception.
                    }
                }
            }
        }

        private static async Task RunHeartbeatLoopAsync(
            SVNMerge merge,
            CancellationToken token,
            string context)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(15000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (token.IsCancellationRequested)
                    return;

                try
                {
                    long elapsedSeconds =
                        (long)Math.Round(stopwatch.Elapsed.TotalSeconds);

                    merge.LogInfo(
                        $"[{context}] Still working... ({elapsedSeconds}s elapsed)");
                }
                catch
                {
                    // Logging must not fault the heartbeat task.
                }
            }
        }

        internal static async Task RunCheckedAsync(
            SVNMerge merge,
            string command,
            string opDir,
            CancellationToken token,
            string context)
        {
            string output = await RunWithHeartbeatAsync(
                merge,
                command,
                opDir,
                true,
                token,
                context).ConfigureAwait(false);

            string svnError = ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                throw new InvalidOperationException(
                    $"svn {command.Trim()} failed: {svnError}");
            }
        }

        internal static async Task RunUpdateOrThrowAsync(
            SVNMerge merge,
            string opDir,
            CancellationToken token,
            string context)
        {
            // --non-interactive + postpone: update before merge must never
            // block on a credential/conflict prompt in the Unity editor.
            string output = await RunWithHeartbeatAsync(
                merge,
                "update --non-interactive --accept postpone",
                opDir,
                true,
                token,
                context).ConfigureAwait(false);

            string svnError = ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
                throw new InvalidOperationException($"svn update failed: {svnError}");

            SVNMerge.MergeFileResult parsed = SvnMergeOutputParser.Parse(output);

            if (parsed != null && (parsed.Conflicts > 0 || parsed.HasTreeConflicts))
            {
                throw new InvalidOperationException(
                    "svn update created conflicts " +
                    $"(Conflicts: {parsed.Conflicts}, Tree: {parsed.HasTreeConflicts}). " +
                    "Resolve them before merging.");
            }

            if (parsed != null && parsed.Skipped > 0)
            {
                throw new InvalidOperationException(
                    $"svn update skipped {parsed.Skipped} path(s); " +
                    "the anchor is not fully updated. Resolve the skipped " +
                    "paths before merging.");
            }
        }

        internal static string BuildCherryPickCommand(
            string sourceUrl,
            IReadOnlyList<long> revisions,
            bool dryRun = false)
        {
            string safeSourceUrl = ValidateSourceUrl(sourceUrl);
            List<long> safeRevisions = ValidateRevisions(revisions, descending: false);

            string revisionArgs = $"-c {string.Join(",", safeRevisions)}";

            string flags =
                $"{(dryRun ? "--dry-run " : string.Empty)}" +
                "--non-interactive --accept postpone";

            return $"merge {revisionArgs} {SvnMergeUrlResolver.EscapeSvnArg(safeSourceUrl)} {flags}";
        }

        internal static string BuildReverseRevisionCommand(
            IReadOnlyList<long> revisions,
            string sourceUrl)
        {
            string safeSourceUrl = ValidateSourceUrl(sourceUrl);

            // Reverse newest first. A single "-c -10,-12" would reverse in
            // the order given; descending order is the safe undo order.
            List<long> descending = ValidateRevisions(revisions, descending: true);

            string revisionArgs =
                $"-c {string.Join(",", descending.Select(revision => $"-{revision}"))}";

            return
                $"merge {revisionArgs} {SvnMergeUrlResolver.EscapeSvnArg(safeSourceUrl)} " +
                "--non-interactive --accept postpone";
        }

        private static string ValidateSourceUrl(string sourceUrl)
        {
            if (string.IsNullOrWhiteSpace(sourceUrl))
                throw new ArgumentException("Merge source URL is empty.", nameof(sourceUrl));

            string trimmed = sourceUrl.Trim();

            if (trimmed.Any(char.IsControl))
            {
                throw new ArgumentException(
                    "Merge source URL contains control characters.",
                    nameof(sourceUrl));
            }

            return trimmed;
        }

        private static List<long> ValidateRevisions(
            IReadOnlyList<long> revisions,
            bool descending)
        {
            if (revisions == null || revisions.Count == 0)
            {
                throw new ArgumentException(
                    "No revisions specified for merge command.",
                    nameof(revisions));
            }

            var seen = new HashSet<long>();
            var result = new List<long>();

            foreach (long revision in revisions)
            {
                if (revision <= 0)
                {
                    throw new ArgumentException(
                        $"Invalid revision r{revision} in merge command.",
                        nameof(revisions));
                }

                if (seen.Add(revision))
                    result.Add(revision);
            }

            if (result.Count == 0)
            {
                throw new ArgumentException(
                    "No valid revisions specified for merge command.",
                    nameof(revisions));
            }

            if (result.Count > SvnMergeLimits.MaxUndoListRevisions)
            {
                throw new ArgumentException(
                    $"Too many revisions in one merge command: {result.Count}. " +
                    $"Limit is {SvnMergeLimits.MaxUndoListRevisions}.",
                    nameof(revisions));
            }

            if (descending)
                result.Sort((a, b) => b.CompareTo(a));

            return result;
        }

        internal static void ProcessMergeResult(
            SVNMerge merge,
            string output,
            bool isDryRun,
            CancellationToken token)
        {
            if (merge == null)
                throw new ArgumentNullException(nameof(merge));

            token.ThrowIfCancellationRequested();

            SVNMerge.MergeFileResult result =
                SvnMergeOutputParser.Parse(output) ?? new SVNMerge.MergeFileResult();

            result.Files ??= new List<SVNMerge.MergeFileInfo>();
            result.SkippedPaths ??= new List<string>();

            string svnError = ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                merge.LogErrorLocal($"[Merge] SVN reported an error: {svnError}");

                // Dry-run callers unblock the UI from OnDryRunCompleted,
                // including blocked/error outcomes. Do not leave it hanging.
                if (isDryRun)
                    merge.RaiseDryRunCompleted(result);

                return;
            }

            bool hasAnything =
                result.Files.Count > 0 ||
                result.RealChanges > 0 ||
                result.Conflicts > 0 ||
                result.Skipped > 0 ||
                result.HasTreeConflicts ||
                result.MergeInfoUpdated;

            if (!hasAnything)
            {
                merge.LogSuccess("Everything is already up to date.");

                if (isDryRun)
                    merge.RaiseDryRunCompleted(result);

                return;
            }

            string summary =
                $"Changes: {result.RealChanges}, Conflicts: {result.Conflicts}, Skipped: {result.Skipped}";

            if (result.MergeInfoUpdated)
                summary += ", MergeInfo updated";

            if (result.HasTreeConflicts)
                summary += ", TREE CONFLICTS";

            if (isDryRun)
            {
                merge.LogInfoBlock("DRY RUN RESULT", summary);
                merge.RaiseDryRunCompleted(result);
            }
            else if (result.Conflicts > 0 || result.HasTreeConflicts)
            {
                merge.LogErrorLocal("[MERGE COMPLETED WITH CONFLICTS] " + summary);
            }
            else if (result.Skipped > 0)
            {
                merge.LogWarning("[MERGE COMPLETED WITH SKIPPED PATHS] " + summary);
            }
            else
            {
                merge.LogSuccessBlock("MERGE COMPLETED", summary);
            }
        }

        internal static bool IsSvnErrorOutput(string output)
        {
            return !string.IsNullOrEmpty(ExtractSvnError(output));
        }

        /// <summary>
        /// Finds a coded SVN diagnostic anywhere in the output, not only at
        /// the start. Merge/update notifications can precede the error line.
        /// Matches "svn: E195012: ...", "svn: W155010: ..." and
        /// "svn: warning: W155010: ...".
        /// </summary>
        internal static string ExtractSvnError(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            foreach (string rawLine in output.Split(
                         new[] { '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();

                if (!line.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                    continue;

                string rest = line.Substring(4).TrimStart();

                if (rest.StartsWith("warning:", StringComparison.OrdinalIgnoreCase))
                    rest = rest.Substring("warning:".Length).TrimStart();

                if (rest.Length >= 7 &&
                    (rest[0] == 'E' || rest[0] == 'W' ||
                     rest[0] == 'e' || rest[0] == 'w') &&
                    char.IsDigit(rest[1]) &&
                    char.IsDigit(rest[2]) &&
                    char.IsDigit(rest[3]) &&
                    char.IsDigit(rest[4]) &&
                    char.IsDigit(rest[5]) &&
                    char.IsDigit(rest[6]))
                {
                    return line;
                }
            }

            return string.Empty;
        }

        internal static bool IsAncestryError(Exception exception)
        {
            string message = GetExceptionText(exception);

            return ContainsIgnoreCase(message, "ancestry") ||
                   ContainsIgnoreCase(message, "unrelated resources") ||
                   ContainsIgnoreCase(message, "reintegrate") ||
                   ContainsIgnoreCase(message, "E195016") ||
                   ContainsIgnoreCase(message, "E195012") ||
                   ContainsIgnoreCase(message, "E195014");
        }

        internal static bool IsMixedRevisionError(Exception exception)
        {
            string message = GetExceptionText(exception);

            return ContainsIgnoreCase(message, "mixed-revision") ||
                   ContainsIgnoreCase(message, "mixed revision") ||
                   ContainsIgnoreCase(message, "E195020");
        }

        internal static bool IsTreeConflictError(Exception exception)
        {
            string message = GetExceptionText(exception);

            return ContainsIgnoreCase(message, "E155035") ||
                   ContainsIgnoreCase(message, "Attempt to add tree conflict") ||
                   ContainsIgnoreCase(message, "tree conflict");
        }

        private static bool ContainsIgnoreCase(string value, string search)
        {
            return !string.IsNullOrEmpty(value) &&
                   value.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetExceptionText(Exception exception)
        {
            if (exception == null)
                return string.Empty;

            var messages = new List<string>();
            var pending = new Stack<Exception>();
            var seen = new HashSet<Exception>();

            pending.Push(exception);

            while (pending.Count > 0)
            {
                Exception current = pending.Pop();

                if (current == null || !seen.Add(current))
                    continue;

                if (!string.IsNullOrWhiteSpace(current.Message))
                    messages.Add(current.Message);

                if (current is AggregateException aggregate)
                {
                    foreach (Exception inner in aggregate.InnerExceptions)
                        pending.Push(inner);
                }
                else if (current.InnerException != null)
                {
                    pending.Push(current.InnerException);
                }
            }

            return string.Join("\n", messages);
        }
    }
}
