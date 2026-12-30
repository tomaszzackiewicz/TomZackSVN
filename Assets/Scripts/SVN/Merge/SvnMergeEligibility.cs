using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Merge eligibility, rollback snapshot capture and cherry-pick
    /// validation. All checks are fail-closed: unparseable mergeinfo
    /// output is an error, never "zero eligible revisions".
    /// </summary>
    internal static class SvnMergeEligibility
    {
        internal static async Task<SvnMergeEligibilityResult> CheckAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceUrl,
            bool sourceIsTrunk,
            bool currentIsTrunk,
            CancellationToken token)
        {
            var result = new SvnMergeEligibilityResult();
            token.ThrowIfCancellationRequested();

            if (!ValidateMergeContext(merge, ctx, sourceUrl, out string contextError))
            {
                result.Error = contextError;
                merge?.LogErrorLocal("[Merge] " + contextError);
                return result;
            }

            string trunkUrl = ctx.TrunkUrl;

            // Do not blindly trust caller flags when the trunk URL is known:
            // a wrong flag would skip the reintegrate sync check.
            bool effectiveSourceIsTrunk = string.IsNullOrWhiteSpace(trunkUrl)
                ? sourceIsTrunk
                : UrlsEqual(sourceUrl, trunkUrl);

            bool effectiveCurrentIsTrunk = string.IsNullOrWhiteSpace(trunkUrl)
                ? currentIsTrunk
                : UrlsEqual(ctx.CurrentUrl, trunkUrl);

            if (!string.IsNullOrWhiteSpace(ctx.CurrentUrl) &&
                UrlsEqual(sourceUrl, ctx.CurrentUrl))
            {
                result.Error = "Merge source is the same as the current working copy URL.";
                merge.LogErrorLocal("[Merge] " + result.Error);
                return result;
            }

            if (!effectiveSourceIsTrunk && effectiveCurrentIsTrunk)
            {
                if (string.IsNullOrWhiteSpace(trunkUrl))
                {
                    result.Error =
                        "Trunk URL is not configured; reintegrate check aborted.";
                    merge.LogErrorLocal("[Merge] " + result.Error);
                    return result;
                }

                merge.LogInfo("[Merge] Reintegrate detected. Checking synchronization...");

                string eligible = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                    merge,
                    $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(trunkUrl)} " +
                    $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} " +
                    "--show-revs eligible --non-interactive",
                    ctx.OpDir,
                    false,
                    token,
                    "Checking Reintegrate Sync").ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (!TryCountMergeInfo(eligible, out long missing, out string syncError))
                {
                    result.Error = "Reintegrate sync check failed: " + syncError;
                    merge.LogErrorLocal("[Merge] " + result.Error);
                    return result;
                }

                if (missing > 0)
                {
                    result.Error =
                        $"Branch is not synchronized with trunk. Missing {missing} revisions.";
                    merge.LogErrorLocal(
                        result.Error + " " +
                        SvnMergeRevisionParser.FormatMergeInfoSummary(eligible));
                    merge.LogWarning(
                        "Sync trunk into the branch first, commit that sync merge, " +
                        "then reintegrate the branch into trunk.");
                    return result;
                }
            }

            string eligibleFromSource = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                merge,
                $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} . " +
                "--show-revs eligible --non-interactive",
                ctx.OpDir,
                false,
                token,
                "Checking Merge Eligibility").ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (!TryCountMergeInfo(
                    eligibleFromSource,
                    out long eligibleCount,
                    out string eligibilityError))
            {
                result.Error = "Eligibility check failed: " + eligibilityError;
                merge.LogErrorLocal("[Merge] " + result.Error);
                return result;
            }

            result.EligibleCount = eligibleCount;
            result.Revisions = SvnMergeRevisionParser.ParseRevisionList(
                eligibleFromSource,
                SvnMergeLimits.MaxUndoListRevisions);

            if (result.EligibleCount == 0)
            {
                merge.LogInfoBlock(
                    "Merge Blocked",
                    effectiveSourceIsTrunk && !effectiveCurrentIsTrunk
                        ? "Branch is already fully synchronized with Trunk."
                        : "No eligible revisions to merge from source.");
                return result;
            }

            // Under the cap the expanded list must be exact. A mismatch means
            // the mergeinfo output was not understood; do not merge on a guess.
            if (result.EligibleCount <= SvnMergeLimits.MaxUndoListRevisions &&
                result.Revisions.Count != result.EligibleCount)
            {
                result.Error =
                    "Eligibility check returned an inconsistent revision list " +
                    $"({result.Revisions.Count} parsed, {result.EligibleCount} counted).";
                merge.LogErrorLocal("[Merge] " + result.Error);
                result.Revisions = new List<long>();
                return result;
            }

            result.Allowed = true;
            return result;
        }

        /// <summary>
        /// Synchronous on purpose: the eligible list was already fetched
        /// by CheckAsync, so capturing the snapshot needs no second
        /// mergeinfo call. Save failure is reported, never swallowed.
        /// </summary>
        internal static SvnMergeSnapshotCaptureResult CaptureSnapshot(
            SVNMerge merge,
            string sourceUrl,
            string workingCopyUrl,
            SvnMergeEligibilityResult eligibility)
        {
            var result = new SvnMergeSnapshotCaptureResult();

            if (merge == null)
            {
                result.Error = "Merge object is not initialized.";
                return result;
            }

            if (eligibility == null)
            {
                result.Error = "Eligibility result is missing; snapshot not created.";
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            result.EligibleCount = eligibility.EligibleCount;

            if (!eligibility.Allowed)
            {
                result.Error = "Merge is not eligible; snapshot not created.";
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            if (string.IsNullOrWhiteSpace(sourceUrl))
            {
                result.Error = "Merge source URL is empty; snapshot not created.";
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            if (string.IsNullOrWhiteSpace(workingCopyUrl))
            {
                // Without the target branch URL, Undo cannot verify that the
                // rollback point belongs to the current branch.
                result.Error =
                    "Working copy URL is unavailable; snapshot not created.";
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            if (result.EligibleCount < 0)
            {
                result.Error = "Eligible revision count is invalid.";
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            if (result.EligibleCount == 0)
            {
                merge.LogInfo("[Snapshot] No eligible revisions; no rollback point created.");
                result.Success = true;
                return result;
            }

            if (result.EligibleCount > SvnMergeLimits.MaxUndoListRevisions)
            {
                merge.LogWarningBlock(
                    "MERGE SNAPSHOT UNAVAILABLE",
                    $"Eligible revisions: {result.EligibleCount}.\n" +
                    $"Automatic Undo supports at most {SvnMergeLimits.MaxUndoListRevisions} exact revisions.\n" +
                    "Merge will continue, but Undo/Cancel from snapshot will not be available.");
                result.Success = true;
                result.RollbackAvailable = false;
                return result;
            }

            // Copy + normalize: never trust order/uniqueness of the caller's
            // list, and never share the list reference with eligibility.
            List<long> revisions = NormalizeRevisions(eligibility.Revisions);
            result.Revisions = revisions;

            if (revisions.Count != result.EligibleCount)
            {
                result.Error =
                    "Eligible revision list is inconsistent " +
                    $"({revisions.Count} valid, {result.EligibleCount} counted); " +
                    "snapshot not created.";
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            long firstPeg = Math.Max(0, revisions[0] - 1);
            long lastEligible = revisions[revisions.Count - 1];

            try
            {
                merge._snapshotManager.SetSnapshot(
                    sourceUrl.Trim(),
                    firstPeg.ToString(),
                    lastEligible.ToString(),
                    string.Join(",", revisions),
                    workingCopyUrl.Trim());
            }
            catch (Exception ex)
            {
                result.Error = "Snapshot data was rejected: " + ex.Message;
                merge.LogErrorLocal("[Snapshot] " + result.Error);
                return result;
            }

            if (!merge._snapshotManager.SaveRollbackSnapshot())
            {
                result.Error = "Failed to save rollback snapshot.";
                merge.LogErrorLocal(
                    "[Snapshot] Failed to save rollback snapshot. " +
                    "Merge aborted before changing the working copy.");
                return result;
            }

            merge.LogInfoBlock(
                "MERGE SNAPSHOT CREATED",
                $"Eligible: {SvnMergeRevisionParser.FormatRevisionSummary(revisions)}\n" +
                "(Undo will reverse exactly these revisions)");

            result.Success = true;
            result.RollbackAvailable = true;
            return result;
        }

        internal static async Task<SvnCherryPickValidationResult> ValidateCherryPickAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceUrl,
            List<long> revisions,
            CancellationToken token)
        {
            var result = new SvnCherryPickValidationResult();
            token.ThrowIfCancellationRequested();

            if (!ValidateMergeContext(merge, ctx, sourceUrl, out string contextError))
            {
                result.Error = contextError;
                merge?.LogErrorLocal("[Cherry-pick] " + contextError);
                return result;
            }

            List<long> normalizedRevisions = NormalizeRevisions(revisions);

            if (normalizedRevisions.Count == 0)
            {
                result.Error = "No valid revisions selected for cherry-pick.";
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            if (normalizedRevisions.Count > SvnMergeLimits.MaxUndoListRevisions)
            {
                result.Error =
                    $"Too many revisions selected ({normalizedRevisions.Count}). " +
                    $"Limit is {SvnMergeLimits.MaxUndoListRevisions} per cherry-pick.";
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            string sourcePathPrefix =
                SvnMergeContextResolver.ComputeSourcePathPrefix(sourceUrl, ctx.RepoRoot);

            if (string.IsNullOrWhiteSpace(sourcePathPrefix))
            {
                result.Error =
                    "Source URL cannot be mapped under the repository root; " +
                    "cherry-pick validation aborted.";
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            string eligible = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                merge,
                $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} . " +
                "--show-revs eligible --non-interactive",
                ctx.OpDir,
                false,
                token,
                "Checking Cherry-Pick Eligibility").ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            if (!TryParseMergeInfoRanges(
                    eligible,
                    out List<SvnRevisionRange> eligibleRanges,
                    out string eligibleError))
            {
                result.Error = "Eligibility check failed: " + eligibleError;
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            List<long> notEligible = normalizedRevisions
                .Where(revision =>
                    !SvnMergeRevisionParser.RevisionRangesContain(eligibleRanges, revision))
                .ToList();

            if (notEligible.Count > 0)
            {
                string merged = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                    merge,
                    $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} . " +
                    "--show-revs merged --non-interactive",
                    ctx.OpDir,
                    false,
                    token,
                    "Checking Merged Revisions").ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                if (!TryParseMergeInfoRanges(
                        merged,
                        out List<SvnRevisionRange> mergedRanges,
                        out string mergedError))
                {
                    result.Error =
                        "Could not verify already-merged revisions: " + mergedError;
                    merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                    return result;
                }

                List<long> alreadyMerged = notEligible
                    .Where(revision =>
                        SvnMergeRevisionParser.RevisionRangesContain(mergedRanges, revision))
                    .ToList();

                List<long> unknown = notEligible
                    .Except(alreadyMerged)
                    .ToList();

                if (alreadyMerged.Count > 0)
                {
                    merge.LogErrorLocal(
                        "[Cherry-pick] Already merged revisions cannot be cherry-picked again: " +
                        SvnMergeRevisionParser.FormatRevisionSummary(alreadyMerged));
                }

                if (unknown.Count > 0)
                {
                    merge.LogErrorLocal(
                        "[Cherry-pick] Revisions are not eligible from this source: " +
                        SvnMergeRevisionParser.FormatRevisionSummary(unknown));
                    merge.LogWarning(
                        "They may belong to another branch/path, predate the branch copy, " +
                        "or the source path in Settings is wrong.");
                }

                result.Error = "Selected revisions are not eligible from this source.";
                return result;
            }

            string logArgs =
                $"log -c {string.Join(",", normalizedRevisions)} -v --xml " +
                $"{SvnMergeUrlResolver.EscapeSvnArg(sourceUrl)} --non-interactive";

            string logXml = await SvnMergeCommandRunner.RunWithHeartbeatAsync(
                merge,
                logArgs,
                ctx.OpDir,
                false,
                token,
                "Reading Cherry-Pick Log").ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            string logError = SvnMergeCommandRunner.ExtractSvnError(logXml);

            if (!string.IsNullOrEmpty(logError))
            {
                result.Error = "Could not read revision log: " + logError;
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            HashSet<long> foundRevisions =
                SvnMergeRevisionParser.ParseLogEntryRevisions(logXml);

            List<long> missingFromLog = normalizedRevisions
                .Where(revision => !foundRevisions.Contains(revision))
                .ToList();

            if (missingFromLog.Count > 0)
            {
                result.Error =
                    "Revisions do not touch the selected source path: " +
                    SvnMergeRevisionParser.FormatRevisionSummary(missingFromLog);
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            result.Preview = SvnMergeRevisionParser.ParseCherryPickLogXml(
                logXml,
                sourcePathPrefix,
                out string commitMessage);

            result.CommitMessage = commitMessage;

            if (result.Preview?.Files == null || result.Preview.Files.Count == 0)
            {
                result.Error =
                    "Selected revisions contain no file changes under the source path.";
                merge.LogErrorLocal("[Cherry-pick] " + result.Error);
                return result;
            }

            result.Valid = true;
            return result;
        }

        private static bool ValidateMergeContext(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceUrl,
            out string error)
        {
            error = string.Empty;

            if (merge == null)
            {
                error = "Merge object is not initialized.";
                return false;
            }

            if (ctx == null)
            {
                error = "Merge context is not initialized.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(ctx.OpDir))
            {
                error = "Working copy anchor directory is unavailable.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(sourceUrl))
            {
                error = "Merge source URL is empty.";
                return false;
            }

            if (sourceUrl.Any(char.IsControl))
            {
                error = "Merge source URL contains control characters.";
                return false;
            }

            return true;
        }

        private static bool UrlsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;

            return string.Equals(
                SVNMerge.Normalize(left.Trim()),
                SVNMerge.Normalize(right.Trim()),
                StringComparison.Ordinal);
        }

        private static List<long> NormalizeRevisions(IEnumerable<long> revisions)
        {
            if (revisions == null)
                return new List<long>();

            return revisions
                .Where(revision => revision > 0)
                .Distinct()
                .OrderBy(revision => revision)
                .ToList();
        }

        private static bool TryCountMergeInfo(
            string output,
            out long count,
            out string error)
        {
            count = 0;

            if (!TryParseMergeInfoRanges(output, out List<SvnRevisionRange> ranges, out error))
                return false;

            foreach (SvnRevisionRange range in ranges)
            {
                if (range.Count > long.MaxValue - count)
                {
                    count = long.MaxValue;
                    break;
                }

                count += range.Count;
            }

            return true;
        }

        private static bool TryParseMergeInfoRanges(
            string output,
            out List<SvnRevisionRange> ranges,
            out string error)
        {
            ranges = new List<SvnRevisionRange>();
            error = string.Empty;

            string svnError = SvnMergeCommandRunner.ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                error = svnError;
                return false;
            }

            if (string.IsNullOrWhiteSpace(output))
                return true;

            ranges = SvnMergeRevisionParser.ParseRevisionRanges(output);

            // Non-empty output that parses to nothing is not "no revisions";
            // it is output we do not understand. Fail closed.
            if (ranges.Count == 0)
            {
                error = "unrecognized mergeinfo output.";
                return false;
            }

            return true;
        }
    }
}
