using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    /// <summary>
    /// Branch/tag discovery with a shared static cache.
    ///
    /// Safety rules:
    /// - a shared scan never runs on one caller's CancellationToken,
    ///   so cancelling one caller cannot poison the others;
    /// - InvalidateCache bumps a generation: scans started before the
    ///   invalidation neither join new callers nor refill the cache;
    /// - a scan that finishes after a project change does not write
    ///   the old project's list into the instance cache;
    /// - cached arrays are cloned at every boundary, UI code cannot
    ///   mutate the cache by mutating a returned array.
    /// </summary>
    public static class SvnMergeDiscovery
    {
        private const double NormalCacheSeconds = 60;
        private const double ForceCoalesceSeconds = 5;
        private const double StaticCacheMaxAgeMinutes = 10;
        private const int MaxStaticCacheEntries = 32;

        private sealed class DiscoveryCacheEntry
        {
            public string[] List;
            public DateTime Utc;
        }

        private sealed class InFlightEntry
        {
            public Task<string[]> Task;
            public int Generation;
        }

        private static readonly object StaticDiscoveryLock = new object();

        private static readonly Dictionary<string, DiscoveryCacheEntry> StaticCache =
            new Dictionary<string, DiscoveryCacheEntry>(StringComparer.Ordinal);

        private static readonly Dictionary<string, InFlightEntry> StaticInFlight =
            new Dictionary<string, InFlightEntry>(StringComparer.Ordinal);

        private static int _cacheGeneration;

        private static string _statsRepoRoot;
        private static string _statsBranchListUrl;
        private static string _statsTagListUrl;
        private static int? _statsBranchCount;
        private static int? _statsTagCount;
        private static string _lastStatsLogKey;
        private static DateTime _lastStatsLogUtc = DateTime.MinValue;

        private static readonly StringComparison PathComparison =
            Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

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
            if (merge == null || !merge.IsReady())
                return;

            token.ThrowIfCancellationRequested();

            var tasks = new List<Task<string[]>>();

            // Only fetch what is actually missing/empty. Previously this
            // always fetched both kinds and relied on the 60 s cache.
            string[] branches = GetCachedValid(merge, true);
            if (branches == null || branches.Length == 0)
                tasks.Add(FetchAvailableBranchesAsync(merge, false, token));

            string[] tags = GetCachedValid(merge, false);
            if (tags == null || tags.Length == 0)
                tasks.Add(FetchAvailableTagsAsync(merge, false, token));

            if (tasks.Count > 0)
                await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public static void InvalidateCache(SVNMerge merge)
        {
            lock (StaticDiscoveryLock)
            {
                // Scans started before this point belong to the old
                // generation: new callers do not join them and they do
                // not refill the cache when they finish. Without this,
                // "create branch -> invalidate -> refresh" could join a
                // pre-creation scan and cache the stale list as fresh.
                _cacheGeneration++;
                StaticCache.Clear();
                PruneCompletedInFlightLocked();
                ResetStatsLocked();
            }

            if (merge == null)
                return;

            lock (merge._discoveryLock)
            {
                merge._branchesCacheValid = false;
                merge._cachedBranches = null;
                merge._branchesCacheUrl = null;
                merge._branchesCacheUtc = DateTime.MinValue;
                merge._branchesFetchTask = null;

                merge._tagsCacheValid = false;
                merge._cachedTags = null;
                merge._tagsCacheUrl = null;
                merge._tagsCacheUtc = DateTime.MinValue;
                merge._tagsFetchTask = null;
            }
        }

        public static void ResetStatsLog()
        {
            lock (StaticDiscoveryLock)
            {
                // Full reset, not only the log key: counts from the
                // previous project/layout must not mix with new ones.
                ResetStatsLocked();
            }
        }

        private static void ResetStatsLocked()
        {
            _statsRepoRoot = null;
            _statsBranchListUrl = null;
            _statsTagListUrl = null;
            _statsBranchCount = null;
            _statsTagCount = null;
            _lastStatsLogKey = null;
            _lastStatsLogUtc = DateTime.MinValue;
        }

        private static async Task<string[]> FetchAvailableAsync(
            SVNMerge merge,
            bool isBranch,
            bool force,
            CancellationToken token)
        {
            if (merge == null)
                return Array.Empty<string>();

            token.ThrowIfCancellationRequested();

            string kind = isBranch ? "Branches" : "Tags";
            string workingDir = merge.SVNManager?.WorkingDir;

            if (!merge.IsReady() || merge.SVNManager == null)
                return GetCachedValid(merge, isBranch) ?? Array.Empty<string>();

            string repoRoot;

            try
            {
                repoRoot = await merge.GetRepoRootSafeAsync(token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[{kind}] Repo root lookup failed: {ex.Message}");
                return GetCachedValid(merge, isBranch) ?? Array.Empty<string>();
            }

            if (!IsCurrentWorkingDir(merge, workingDir))
            {
                // Project changed while resolving the repo root. The
                // result belongs to the old project; do not hand its
                // branches to the new project's UI.
                return Array.Empty<string>();
            }

            repoRoot = NormalizeRepoRoot(repoRoot);

            if (repoRoot == null)
            {
                merge.LogErrorLocal($"[{kind}] Repo root not found.");
                return GetCachedValid(merge, isBranch) ?? Array.Empty<string>();
            }

            // listUrl is now a cache key, not a single container URL:
            // one scan expands every configured pattern for this kind.
            string listUrl;
            SvnPathSettings paths;
            List<string> patterns;

            try
            {
                paths = SvnPathSettings.LoadFor(workingDir);

                if (paths == null)
                    throw new SvnPathException("Path settings are unavailable.");

                if (!SvnLayoutResolver.TryValidateLayoutPatterns(
                        paths, out string patternError))
                {
                    throw new SvnPathException(patternError);
                }

                patterns = isBranch
                    ? SvnLayoutResolver.GetEffectiveBranchPatterns(paths)
                    : SvnLayoutResolver.GetEffectiveTagPatterns(paths);

                if (patterns.Count == 0)
                {
                    throw new SvnPathException(
                        $"{kind} layout has no root patterns in Path Settings.");
                }

                listUrl = repoRoot + "|" +
                          (isBranch ? "branch" : "tag") + "|" +
                          SvnLayoutResolver.GetLayoutSignature(paths);
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[{kind}] {ex.Message}");
                return GetCachedValid(merge, isBranch) ?? Array.Empty<string>();
            }

            Task<string[]> task = null;
            TaskCompletionSource<string[]> startScan = null;
            string[] cacheHit = null;
            DateTime cacheHitUtc = DateTime.MinValue;
            int generation;

            lock (StaticDiscoveryLock)
            {
                PruneStaticCacheLocked();
                PruneCompletedInFlightLocked();
                generation = _cacheGeneration;

                if (StaticCache.TryGetValue(listUrl, out DiscoveryCacheEntry entry) &&
                    entry.List != null)
                {
                    double ageSeconds =
                        (DateTime.UtcNow - entry.Utc).TotalSeconds;

                    // Normal fetch: 60 s cache.
                    // Force: coalesce double refresh within 5 s.
                    // Explicit InvalidateCache clears this, so Refresh
                    // after creating a branch still scans immediately.
                    if ((!force && ageSeconds < NormalCacheSeconds) ||
                        (force && ageSeconds < ForceCoalesceSeconds))
                    {
                        cacheHit = Clone(entry.List);
                        cacheHitUtc = entry.Utc;
                    }
                }

                if (cacheHit == null)
                {
                    if (StaticInFlight.TryGetValue(listUrl, out InFlightEntry inFlight) &&
                        inFlight.Generation == generation &&
                        inFlight.Task != null &&
                        !inFlight.Task.IsCompleted)
                    {
                        task = inFlight.Task;
                    }
                    else
                    {
                        // Register the task under the lock, start the scan
                        // after releasing it: the scan's synchronous part
                        // must not run while holding the static lock.
                        startScan = new TaskCompletionSource<string[]>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        task = startScan.Task;

                        StaticInFlight[listUrl] = new InFlightEntry
                        {
                            Task = task,
                            Generation = generation
                        };
                    }
                }
            }

            if (cacheHit != null)
            {
                if (IsCurrentGeneration(generation) &&
                    IsCurrentWorkingDir(merge, workingDir))
                {
                    // Preserve the original timestamp: a cache hit must
                    // not make the instance cache look freshly scanned.
                    SetCache(merge, isBranch, cacheHit, listUrl, cacheHitUtc);
                    RecordStats(
                        merge, isBranch, repoRoot, listUrl,
                        cacheHit.Length, force, generation);
                }

                return Clone(cacheHit);
            }

            if (startScan != null)
            {
                _ = RunScanAndCompleteAsync(
                    startScan, merge, isBranch, kind,
                    workingDir, repoRoot, listUrl, paths, patterns,
                    force, generation);
            }

            try
            {
                string[] list = await AwaitWithCancellationAsync(task, token)
                    .ConfigureAwait(false);

                if (list == null)
                {
                    return GetCachedValid(merge, isBranch, listUrl) ??
                           Array.Empty<string>();
                }

                if (IsCurrentGeneration(generation) &&
                    IsCurrentWorkingDir(merge, workingDir))
                {
                    SetCache(merge, isBranch, list, listUrl, DateTime.UtcNow);
                }

                return Clone(list);
            }
            catch (OperationCanceledException)
            {
                // Only this caller cancelled. The shared scan keeps
                // running and still fills the cache for everyone else.
                throw;
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[{kind}] Scan failed: {ex.Message}");
                return GetCachedValid(merge, isBranch, listUrl) ??
                       Array.Empty<string>();
            }
            finally
            {
                lock (StaticDiscoveryLock)
                {
                    // Remove only a completed scan. A cancelled caller
                    // must not unregister a scan others still await.
                    if (task.IsCompleted &&
                        StaticInFlight.TryGetValue(listUrl, out InFlightEntry current) &&
                        ReferenceEquals(current.Task, task))
                    {
                        StaticInFlight.Remove(listUrl);
                    }
                }
            }
        }

        private static async Task RunScanAndCompleteAsync(
            TaskCompletionSource<string[]> completion,
            SVNMerge merge,
            bool isBranch,
            string kind,
            string workingDir,
            string repoRoot,
            string listUrl,
            SvnPathSettings paths,
            List<string> patterns,
            bool force,
            int generation)
        {
            try
            {
                string[] list = await FetchAvailableCoreAsync(
                        merge, isBranch, kind, workingDir,
                        repoRoot, listUrl, paths, patterns,
                        force, generation)
                    .ConfigureAwait(false);

                completion.TrySetResult(list);
            }
            catch (Exception ex)
            {
                try
                {
                    merge.LogErrorLocal($"[{kind}] Scan failed: {ex.Message}");
                }
                catch
                {
                }

                completion.TrySetResult(null);
            }
        }

        private static async Task<string[]> FetchAvailableCoreAsync(
            SVNMerge merge,
            bool isBranch,
            string kind,
            string workingDir,
            string repoRoot,
            string listUrl,
            SvnPathSettings paths,
            List<string> patterns,
            bool force,
            int generation)
        {
            try
            {
                // Shared scan: never tied to one caller's token. The
                // first caller cancelling used to fail the scan for
                // every joiner and return their stale cache instead.
                string[] list = await ExpandPatternsAsync(
                        merge, isBranch, paths, patterns, repoRoot)
                    .ConfigureAwait(false);

                if (list == null)
                {
                    merge.LogErrorLocal($"[{kind}] List failed, keeping cached value.");
                    return null;
                }

                lock (StaticDiscoveryLock)
                {
                    if (generation == _cacheGeneration)
                    {
                        StaticCache[listUrl] = new DiscoveryCacheEntry
                        {
                            List = Clone(list),
                            Utc = DateTime.UtcNow
                        };

                        PruneStaticCacheLocked();
                    }
                }

                if (IsCurrentGeneration(generation) &&
                    IsCurrentWorkingDir(merge, workingDir))
                {
                    SetCache(merge, isBranch, list, listUrl, DateTime.UtcNow);
                    RecordStats(
                        merge, isBranch, repoRoot, listUrl,
                        list.Length, force, generation);
                }

                return list;
            }
            catch (Exception ex)
            {
                merge.LogErrorLocal($"[{kind}] Scan failed: {ex.Message}");
                return null;
            }
        }

        private static async Task<string[]> ExpandPatternsAsync(
            SVNMerge merge,
            bool isBranch,
            SvnPathSettings paths,
            List<string> patterns,
            string repoRoot)
        {
            var displayNames = new HashSet<string>(StringComparer.Ordinal);
            bool anyPatternListed = false;
            bool defaultPatternFailed = false;

            string defaultPattern = JoinRepoPath(
                isBranch ? paths.BranchesRepoPath : paths.TagsRepoPath, "*");

            foreach (string pattern in patterns)
            {
                List<string> candidates = await ExpandPatternAsync(
                        merge, pattern, repoRoot)
                    .ConfigureAwait(false);

                if (candidates == null)
                {
                    // A missing additional container (e.g. hotfixes/)
                    // must not kill discovery of the classic layout.
                    // A missing default container is a real failure:
                    // keep the previous cache instead of emptying UI.
                    if (string.Equals(pattern, defaultPattern, StringComparison.Ordinal))
                        defaultPatternFailed = true;

                    continue;
                }

                anyPatternListed = true;

                foreach (string candidate in candidates)
                {
                    SvnLayoutResolver.RepoPathKind candidateKind =
                        SvnLayoutResolver.ClassifyRepoPath(
                            candidate, paths, out string rootName);

                    bool wanted = isBranch
                        ? candidateKind == SvnLayoutResolver.RepoPathKind.Branch
                        : candidateKind == SvnLayoutResolver.RepoPathKind.Tag;

                    if (wanted && !string.IsNullOrEmpty(rootName))
                        displayNames.Add(rootName);
                }
            }

            if (defaultPatternFailed || !anyPatternListed)
                return null;

            return NormalizeDisplayList(displayNames);
        }

        // null = a container on the way could not be listed.
        // Exact patterns return an empty list when the root is absent.
        private static async Task<List<string>> ExpandPatternAsync(
            SVNMerge merge,
            string pattern,
            string repoRoot)
        {
            string[] segments = pattern.Split('/');
            var current = new List<string> { string.Empty };

            foreach (string segment in segments)
            {
                var next = new HashSet<string>(StringComparer.Ordinal);

                if (segment != "*")
                {
                    foreach (string prefix in current)
                        next.Add(JoinRepoPath(prefix, segment));
                }
                else
                {
                    foreach (string prefix in current)
                    {
                        string url = SvnLayoutResolver.BuildUrl(repoRoot, prefix);

                        string[] rawChildren = await merge
                            .GetRepoListAsync(url, CancellationToken.None)
                            .ConfigureAwait(false);

                        if (rawChildren == null)
                            return null;

                        foreach (string child in NormalizeList(rawChildren))
                            next.Add(JoinRepoPath(prefix, child));
                    }
                }

                current = next.ToList();

                if (current.Count > 5000)
                    return null;
            }

            if (segments.Contains("*"))
                return current;

            // Exact root, e.g. experiments/New: verify it exists as a
            // directory in its parent instead of listing it directly
            // (listing a file would also succeed).
            string parent = string.Join("/", segments.Take(segments.Length - 1));
            string leaf = segments[segments.Length - 1];

            string[] siblings = await merge
                .GetRepoListAsync(
                    SvnLayoutResolver.BuildUrl(repoRoot, parent),
                    CancellationToken.None)
                .ConfigureAwait(false);

            if (siblings == null)
                return new List<string>();

            return NormalizeList(siblings).Contains(leaf)
                ? current
                : new List<string>();
        }

        private static string JoinRepoPath(string a, string b)
        {
            if (string.IsNullOrEmpty(a))
                return b ?? string.Empty;

            if (string.IsNullOrEmpty(b))
                return a;

            return a + "/" + b;
        }

        private static string[] NormalizeDisplayList(IEnumerable<string> rawList)
        {
            if (rawList == null)
                return Array.Empty<string>();

            // Display names may contain '/': feature/New, hotfixes/123,
            // shelves/team/New. Classic names stay bare: Asuka.
            return rawList
                .Select(name => (name ?? string.Empty).Trim().Trim('/'))
                .Where(name => name.Length > 0)
                .Where(name => name.IndexOf('\\') < 0)
                .Where(name => !name.Any(char.IsControl))
                .Where(name => !name.StartsWith("*", StringComparison.Ordinal))
                .Where(name => !name.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase))
                .Where(name => !name.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        private static async Task<string[]> AwaitWithCancellationAsync(
            Task<string[]> task,
            CancellationToken token)
        {
            if (!token.CanBeCanceled)
                return await task.ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            var cancelled = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(task, cancelled.Task)
                    .ConfigureAwait(false);

                if (!ReferenceEquals(completed, task))
                    throw new OperationCanceledException(token);

                return await task.ConfigureAwait(false);
            }
        }

        private static void RecordStats(
            SVNMerge merge,
            bool isBranch,
            string repoRoot,
            string listUrl,
            int count,
            bool forceLog,
            int generation)
        {
            if (merge == null)
                return;

            string normalizedRepoRoot =
                (repoRoot ?? string.Empty).Trim().TrimEnd('/');
            string message = null;

            lock (StaticDiscoveryLock)
            {
                if (generation != _cacheGeneration)
                    return;

                if (!string.Equals(
                        _statsRepoRoot,
                        normalizedRepoRoot,
                        StringComparison.Ordinal))
                {
                    ResetStatsLocked();
                    _statsRepoRoot = normalizedRepoRoot;
                }

                if (isBranch)
                {
                    _statsBranchCount = count;
                    _statsBranchListUrl = listUrl;
                }
                else
                {
                    _statsTagCount = count;
                    _statsTagListUrl = listUrl;
                }

                if (_statsBranchCount.HasValue && _statsTagCount.HasValue &&
                    _statsBranchListUrl != null && _statsTagListUrl != null)
                {
                    string key =
                        $"{_statsRepoRoot}|{_statsBranchListUrl}|{_statsTagListUrl}|" +
                        $"{_statsBranchCount.Value}|{_statsTagCount.Value}";

                    bool changed = !string.Equals(
                        _lastStatsLogKey, key, StringComparison.Ordinal);
                    bool forceAgain = forceLog &&
                        (DateTime.UtcNow - _lastStatsLogUtc).TotalSeconds >= 2;

                    if (changed || forceAgain)
                    {
                        _lastStatsLogKey = key;
                        _lastStatsLogUtc = DateTime.UtcNow;
                        message =
                            $"[Discovery] Branches found: {_statsBranchCount.Value} | " +
                            $"Tags found: {_statsTagCount.Value}";
                    }
                }
            }

            if (message != null)
                merge.LogInfo(message);
        }

        private static string[] GetCachedValid(
            SVNMerge merge,
            bool isBranch,
            string listUrl = null)
        {
            if (merge == null)
                return null;

            lock (merge._discoveryLock)
            {
                bool valid = isBranch
                    ? merge._branchesCacheValid
                    : merge._tagsCacheValid;

                string[] list = isBranch
                    ? merge._cachedBranches
                    : merge._cachedTags;

                string cacheUrl = isBranch
                    ? merge._branchesCacheUrl
                    : merge._tagsCacheUrl;

                if (!valid || list == null)
                    return null;

                // A cached list for another layout must not be
                // presented as the current layout's result.
                if (listUrl != null &&
                    !string.Equals(cacheUrl, listUrl, StringComparison.Ordinal))
                {
                    return null;
                }

                return Clone(list);
            }
        }

        private static void SetCache(
            SVNMerge merge,
            bool isBranch,
            string[] list,
            string listUrl,
            DateTime cacheUtc)
        {
            lock (merge._discoveryLock)
            {
                if (isBranch)
                {
                    merge._cachedBranches = Clone(list);
                    merge._branchesCacheUrl = listUrl;
                    merge._branchesCacheUtc = cacheUtc;
                    Volatile.Write(ref merge._branchesCacheValid, list != null);
                }
                else
                {
                    merge._cachedTags = Clone(list);
                    merge._tagsCacheUrl = listUrl;
                    merge._tagsCacheUtc = cacheUtc;
                    Volatile.Write(ref merge._tagsCacheValid, list != null);
                }
            }
        }

        private static bool IsCurrentGeneration(int generation)
        {
            lock (StaticDiscoveryLock)
            {
                return generation == _cacheGeneration;
            }
        }

        private static bool IsCurrentWorkingDir(SVNMerge merge, string workingDir)
        {
            string current = merge?.SVNManager?.WorkingDir;

            return string.Equals(
                (current ?? string.Empty).Trim(),
                (workingDir ?? string.Empty).Trim(),
                PathComparison);
        }

        private static void PruneStaticCacheLocked()
        {
            DateTime now = DateTime.UtcNow;

            var expired = StaticCache
                .Where(pair =>
                    pair.Value == null ||
                    pair.Value.List == null ||
                    (now - pair.Value.Utc).TotalMinutes > StaticCacheMaxAgeMinutes)
                .Select(pair => pair.Key)
                .ToList();

            foreach (string key in expired)
                StaticCache.Remove(key);

            while (StaticCache.Count > MaxStaticCacheEntries)
            {
                string oldestKey = StaticCache
                    .OrderBy(pair => pair.Value.Utc)
                    .First().Key;

                StaticCache.Remove(oldestKey);
            }
        }

        private static void PruneCompletedInFlightLocked()
        {
            var completed = StaticInFlight
                .Where(pair => pair.Value?.Task == null || pair.Value.Task.IsCompleted)
                .Select(pair => pair.Key)
                .ToList();

            foreach (string key in completed)
                StaticInFlight.Remove(key);
        }

        private static string NormalizeRepoRoot(string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
                return null;

            string trimmed = repoRoot.Trim().TrimEnd('/');

            if (trimmed.Any(char.IsControl) ||
                trimmed.Any(char.IsWhiteSpace) ||
                !trimmed.Contains("://") ||
                !string.IsNullOrEmpty(
                    SvnMergeCommandRunner.ExtractSvnError(trimmed)))
            {
                return null;
            }

            return trimmed;
        }

        private static string[] NormalizeList(IEnumerable<string> rawList)
        {
            if (rawList == null)
                return Array.Empty<string>();

            return rawList
                .Select(name => (name ?? string.Empty).Trim().TrimEnd('/'))
                .Where(name => name.Length > 0)
                .Where(name => name.IndexOf('/') < 0 &&
                               name.IndexOf('\\') < 0)
                .Where(name => !name.Any(char.IsControl))
                .Where(name => !name.StartsWith("*", StringComparison.Ordinal))
                .Where(name => !name.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase))
                .Where(name => !name.StartsWith("svn:", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(name => name, StringComparer.Ordinal)
                .ToArray();
        }

        private static string[] Clone(string[] list)
        {
            return list == null ? null : (string[])list.Clone();
        }
    }
}
