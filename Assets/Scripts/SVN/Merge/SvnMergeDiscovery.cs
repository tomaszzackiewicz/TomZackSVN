using System;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    public static class SvnMergeDiscovery
    {
        public static async Task<string[]> FetchAvailableBranchesAsync(
            SVNMerge merge,
            bool force = false,
            CancellationToken token = default)
        {
            return await FetchAvailableAsync(merge, true, force, token).ConfigureAwait(false);
        }

        public static async Task<string[]> FetchAvailableTagsAsync(
            SVNMerge merge,
            bool force = false,
            CancellationToken token = default)
        {
            return await FetchAvailableAsync(merge, false, force, token).ConfigureAwait(false);
        }

        public static async Task RefreshIfEmptyAsync(
            SVNMerge merge,
            CancellationToken token = default)
        {
            if (merge == null)
                return;

            if (!merge.IsReady())
            {
                merge.LogInfo("[RefreshIfEmpty] Not ready, skipped.");
                return;
            }

            await Task.WhenAll(
                FetchAvailableBranchesAsync(merge, false, token),
                FetchAvailableTagsAsync(merge, false, token)).ConfigureAwait(false);
        }

        private static async Task<string[]> FetchAvailableAsync(
            SVNMerge merge,
            bool isBranch,
            bool force,
            CancellationToken token)
        {
            if (merge == null)
                return Array.Empty<string>();

            string kind = isBranch ? "Branches" : "Tags";
            string folder = isBranch ? "branches" : "tags";

            if (!merge.IsReady())
            {
                merge.LogInfo($"[{kind}] Project not ready yet, returning cached or empty.");
                return GetCached(merge, isBranch) ?? Array.Empty<string>();
            }

            if (IsFetching(merge, isBranch))
            {
                merge.LogInfo($"[{kind}] Fetch already in progress, returning cache.");
                return GetCached(merge, isBranch) ?? Array.Empty<string>();
            }

            if (!force && IsCacheValid(merge, isBranch) && GetCached(merge, isBranch) != null)
            {
                merge.LogInfo("[Cache] Using cached " + folder + ".");
                return GetCached(merge, isBranch);
            }

            bool ownsOperation = false;

            try
            {
                if (isBranch)
                {
                    if (Interlocked.CompareExchange(ref merge._isFetchingBranchesFlag, 1, 0) != 0)
                        return GetCached(merge, isBranch) ?? Array.Empty<string>();
                }
                else
                {
                    if (Interlocked.CompareExchange(ref merge._isFetchingTagsFlag, 1, 0) != 0)
                        return GetCached(merge, isBranch) ?? Array.Empty<string>();
                }

                ownsOperation = true;

                if (!force && IsCacheValid(merge, isBranch) && GetCached(merge, isBranch) != null)
                    return GetCached(merge, isBranch);

                if (merge.SVNManager == null)
                {
                    merge.LogErrorLocal($"[{kind}] SVN Manager is not initialized.");
                    return GetCached(merge, isBranch) ?? Array.Empty<string>();
                }

                token.ThrowIfCancellationRequested();

                string repoRoot = await merge.GetRepoRootSafeAsync(token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(repoRoot) || IsSvnErrorOutput(repoRoot))
                {
                    merge.LogErrorLocal($"[{kind}] Repo root not found.");
                    return GetCached(merge, isBranch) ?? Array.Empty<string>();
                }

                string listUrl = $"{repoRoot.TrimEnd('/')}/{folder}";

                merge.LogInfo($"[{kind}] Scanning at: {listUrl}");

                string[] list = await merge.GetRepoListAsync(listUrl, token).ConfigureAwait(false);

                if (list == null)
                {
                    merge.LogErrorLocal($"[{kind}] List failed, keeping cached value.");
                    return GetCached(merge, isBranch) ?? Array.Empty<string>();
                }

                SetCache(merge, isBranch, list);

                if (list.Length == 0)
                {
                    merge.LogInfo($"[{kind}] No {folder} found, folder may be empty or not exist yet.");
                    return list;
                }

                merge.LogSuccess($"Found {list.Length} {folder}.");
                return list;
            }
            catch (OperationCanceledException)
            {
                merge.LogWarning($"[{kind}] Fetch cancelled.");
                return GetCached(merge, isBranch) ?? Array.Empty<string>();
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[{kind}] Scan failed: {ex.Message}");
                return GetCached(merge, isBranch) ?? Array.Empty<string>();
            }
            finally
            {
                if (ownsOperation)
                {
                    if (isBranch)
                        Interlocked.Exchange(ref merge._isFetchingBranchesFlag, 0);
                    else
                        Interlocked.Exchange(ref merge._isFetchingTagsFlag, 0);
                }
            }
        }

        private static string[] GetCached(SVNMerge merge, bool isBranch)
        {
            return isBranch ? merge._cachedBranches : merge._cachedTags;
        }

        private static bool IsCacheValid(SVNMerge merge, bool isBranch)
        {
            return isBranch
                ? Volatile.Read(ref merge._branchesCacheValid)
                : Volatile.Read(ref merge._tagsCacheValid);
        }

        private static bool IsFetching(SVNMerge merge, bool isBranch)
        {
            return isBranch
                ? Interlocked.CompareExchange(ref merge._isFetchingBranchesFlag, 0, 0) == 1
                : Interlocked.CompareExchange(ref merge._isFetchingTagsFlag, 0, 0) == 1;
        }

        private static void SetCache(SVNMerge merge, bool isBranch, string[] list)
        {
            if (isBranch)
            {
                merge._cachedBranches = list;
                Volatile.Write(ref merge._branchesCacheValid, true);
            }
            else
            {
                merge._cachedTags = list;
                Volatile.Write(ref merge._tagsCacheValid, true);
            }
        }

        private static bool IsSvnErrorOutput(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;

            string trimmed = output.TrimStart();

            return trimmed.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("svn: W", StringComparison.OrdinalIgnoreCase);
        }
    }
}