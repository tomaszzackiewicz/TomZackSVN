using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SVN.Core
{
    public sealed class SvnAncestryReport
    {
        public bool Ok;
        public string SourceUrl = string.Empty;
        public string TargetUrl = string.Empty;
        public string OperationDir = string.Empty;
        public string SourceRepoPath = string.Empty;
        public string TargetRepoPath = string.Empty;
        public readonly List<string> Errors = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Info = new List<string>();
        public readonly List<string> SourceLine = new List<string>();
        public readonly List<string> TargetLine = new List<string>();
    }

    public static class SvnAncestryGate
    {
        private const int MaxHops = 24;
        private const int CacheTtlSeconds = 60;
        private const int MaxCacheEntries = 256;

        private sealed class AncestryCacheEntry
        {
            public List<string> Line;
            public string Uuid;
            public DateTime Utc;
        }

        private sealed class UuidResult
        {
            public string Uuid = string.Empty;
            public string Error = string.Empty;
        }

        private sealed class HistoryResult
        {
            public readonly List<string> Line = new List<string>();
            public bool Complete;
            public string Error = string.Empty;
        }

        private static readonly object AncestryCacheLock = new object();

        private static readonly Dictionary<string, AncestryCacheEntry> HistoryCache =
            new Dictionary<string, AncestryCacheEntry>(StringComparer.Ordinal);

        private static readonly Dictionary<string, AncestryCacheEntry> UuidCache =
            new Dictionary<string, AncestryCacheEntry>(StringComparer.Ordinal);

        public static void InvalidateCache()
        {
            lock (AncestryCacheLock)
            {
                HistoryCache.Clear();
                UuidCache.Clear();
            }
        }

        public static async Task<SvnAncestryReport> ValidateAsync(
            string operationDir,
            SvnPathSettings s,
            string sourceRepoPath,
            CancellationToken ct)
        {
            var r = new SvnAncestryReport
            {
                OperationDir = (operationDir ?? string.Empty).Trim()
            };

            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(operationDir))
            {
                r.Errors.Add("Operation directory is empty.");
                return r;
            }

            if (s == null)
            {
                r.Errors.Add("Path settings are missing.");
                return r;
            }

            string rawSource = (sourceRepoPath ?? string.Empty)
                .Trim()
                .Replace('\\', '/');

            if (rawSource.StartsWith("^/", StringComparison.Ordinal))
                rawSource = rawSource.Substring(2);

            rawSource = rawSource.TrimStart('/');

            if (!SvnLayoutResolver.TryNormalizeRepoPath(
                    rawSource, out string normalizedSource, out string sourceError))
            {
                r.Errors.Add("Invalid merge/switch source: " + sourceError);
                return r;
            }

            operationDir = operationDir.Trim();
            SvnWcInfo wc = await SvnWcInfo.ReadAsync(operationDir, ct)
                .ConfigureAwait(false);

            // Auto-anchor: container checkout (^/, ^/branches, ^/tags) is not
            // an operation root. Resolve it to the local trunk/branch folder
            // instead of failing ancestry. This also repairs/saves the anchor.
            if (wc.IsContainerCheckout(s))
            {
                try
                {
                    string resolved = await s.ResolveOperationDirAsync(operationDir, ct)
                        .ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(resolved) &&
                        !PathsEqual(resolved, operationDir))
                    {
                        operationDir = resolved.Trim();
                        r.OperationDir = operationDir;
                        wc = await SvnWcInfo.ReadAsync(operationDir, ct)
                            .ConfigureAwait(false);
                        r.Warnings.Add(
                            "Operation directory was auto-anchored to: " + operationDir);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (SvnPathException ex)
                {
                    r.Warnings.Add("Auto-anchor failed: " + ex.Message);
                }
            }

            string repoRoot = (wc.RepoRoot ?? string.Empty).Trim().TrimEnd('/');

            if (!string.IsNullOrWhiteSpace(s.RepoRootUrl) &&
                !UrlsEqual(s.RepoRootUrl, repoRoot))
            {
                r.Warnings.Add(
                    "Path Settings repo root differs from the working copy; " +
                    "using the working-copy repo root.");
            }

            r.TargetUrl = (wc.Url ?? string.Empty).Trim();
            r.TargetRepoPath = wc.RepoPath;
            r.SourceRepoPath = normalizedSource;
            r.SourceUrl = SvnLayoutResolver.BuildUrl(repoRoot, normalizedSource);
            r.Info.Add($"WC: {wc.RelativeUrl} @ r{wc.Revision} (anchor: {operationDir})");

            if (wc.IsContainerCheckout(s))
            {
                r.Errors.Add(
                    $"Operation directory is still anchored at '{wc.RelativeUrl}' (root/container), not at a branch root.\n" +
                    $"Auto-anchor did not resolve a branch root. Check layout paths: trunk='{s.TrunkPath}', branches='{s.BranchesPath}', tags='{s.TagsPath}', and that the local '{s.TrunkPath}' directory exists and is versioned.\n" +
                    "Switching or merging the container directory would cause E195012.");
            }

            if (IsContainerRepoPath(normalizedSource, s))
            {
                r.Errors.Add(
                    $"Source '{normalizedSource}' is a container, not a trunk/branch/tag root.");
            }

            if (string.Equals(normalizedSource, wc.RepoPath, StringComparison.Ordinal))
            {
                r.Errors.Add("Source and working copy are the same repository path.");
            }

            if (IsDescendantOfTrunk(normalizedSource, s))
            {
                r.Errors.Add(
                    $"Source '{normalizedSource}' is a subfolder of trunk, not an operation root.");
            }

            if (IsDescendantOfTrunk(wc.RepoPath, s))
            {
                r.Errors.Add(
                    $"Working copy '{wc.RepoPath}' is a subfolder of trunk, not an operation root.");
            }

            if (r.Errors.Count > 0)
            {
                r.Ok = false;
                return r;
            }

            // UUID + both history lines in parallel; cached briefly.
            Task<UuidResult> sourceUuidTask =
                GetUuidSafeAsync(r.SourceUrl, operationDir, ct);
            Task<HistoryResult> sourceLineTask =
                GetHistoryLineSafeAsync(r.SourceUrl, repoRoot, operationDir, ct);
            Task<HistoryResult> targetLineTask =
                GetHistoryLineSafeAsync(r.TargetUrl, repoRoot, operationDir, ct);

            await Task.WhenAll(sourceUuidTask, sourceLineTask, targetLineTask)
                .ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            UuidResult sourceUuid = sourceUuidTask.Result;
            HistoryResult sourceHistory = sourceLineTask.Result;
            HistoryResult targetHistory = targetLineTask.Result;

            if (!string.IsNullOrWhiteSpace(sourceUuid.Error))
            {
                r.Warnings.Add(
                    "Could not verify repository UUID for source: " + sourceUuid.Error);
            }
            else if (string.IsNullOrWhiteSpace(wc.Uuid) ||
                     string.IsNullOrWhiteSpace(sourceUuid.Uuid))
            {
                r.Warnings.Add("Could not verify repository UUID for source or working copy.");
            }
            else if (!string.Equals(
                         wc.Uuid, sourceUuid.Uuid,
                         StringComparison.OrdinalIgnoreCase))
            {
                r.Errors.Add("Repository UUID mismatch between source and working copy.");
            }

            AddHistoryResult(r, "source", sourceHistory, r.SourceLine);
            AddHistoryResult(r, "target", targetHistory, r.TargetLine);

            r.Info.Add("Source line: " + (r.SourceLine.Count > 0 ? string.Join(" -> ", r.SourceLine) : "(none)"));
            r.Info.Add("Target line: " + (r.TargetLine.Count > 0 ? string.Join(" -> ", r.TargetLine) : "(none)"));

            var targetMeaningful = new HashSet<string>(
                r.TargetLine.Where(path => IsMeaningfulAncestor(path, s)),
                StringComparer.Ordinal);

            List<string> shared = r.SourceLine
                .Where(path => IsMeaningfulAncestor(path, s) &&
                               targetMeaningful.Contains(path))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (shared.Count == 0)
            {
                bool incomplete =
                    !sourceHistory.Complete || !targetHistory.Complete;

                List<string> hints = r.TargetLine
                    .Skip(1)
                    .Where(path => IsMeaningfulAncestor(path, s))
                    .Distinct(StringComparer.Ordinal)
                    .Take(5)
                    .ToList();

                string hint = hints.Count > 0
                    ? string.Join(", ", hints)
                    : "a branch sharing history via 'svn copy'";

                r.Errors.Add(
                    (incomplete
                        ? "Could not establish a common history line.\n"
                        : "No common history line (this is NOT a directory hierarchy problem).\n") +
                    $"Set source to one of: {hint}.\n" +
                    "If the branch was created via 'svn add' instead of 'svn copy' — recreate it via svn copy.");
            }
            else
            {
                r.Info.Add("Common ancestor: " + shared[0]);
            }

            if (r.Errors.Count == 0)
            {
                try
                {
                    string eligible = await SvnRunner.RunAsync(
                            "mergeinfo --non-interactive " +
                            SvnMergeUrlResolver.EscapeSvnArg(r.SourceUrl) +
                            " . --show-revs eligible",
                            operationDir, false, ct)
                        .ConfigureAwait(false);

                    string svnError = ExtractSvnError(eligible);
                    if (!string.IsNullOrEmpty(svnError))
                    {
                        r.Errors.Add(
                            "mergeinfo --show-revs eligible failed: " + svnError);
                    }
                    else
                    {
                        int ranges = (eligible ?? string.Empty)
                            .Split(new[] { '\r', '\n' },
                                StringSplitOptions.RemoveEmptyEntries)
                            .Count(line => !string.IsNullOrWhiteSpace(line));

                        r.Info.Add(ranges == 0
                            ? "Mergeinfo eligible: none."
                            : $"Mergeinfo eligible: {ranges} range(s).");
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    r.Errors.Add(
                        "mergeinfo --show-revs eligible failed: " + ex.Message);
                }
            }

            r.Ok = r.Errors.Count == 0;
            return r;
        }

        private static void AddHistoryResult(
            SvnAncestryReport report,
            string label,
            HistoryResult history,
            List<string> destination)
        {
            destination.AddRange(history.Line);

            if (!string.IsNullOrWhiteSpace(history.Error))
            {
                string message =
                    $"Could not fully read {label} history: {history.Error}";

                if (history.Line.Count == 0)
                    report.Errors.Add(message);
                else
                    report.Warnings.Add(message);
            }
            else if (!history.Complete)
            {
                report.Warnings.Add($"{label} history line is incomplete.");
            }
        }

        private static async Task<UuidResult> GetUuidSafeAsync(
            string url, string dir, CancellationToken ct)
        {
            try
            {
                return await GetUuidAsync(url, dir, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new UuidResult { Error = ex.Message };
            }
        }

        private static async Task<HistoryResult> GetHistoryLineSafeAsync(
            string url, string repoRoot, string dir, CancellationToken ct)
        {
            try
            {
                return await GetHistoryLineAsync(url, repoRoot, dir, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new HistoryResult { Error = ex.Message };
            }
        }

        private static async Task<UuidResult> GetUuidAsync(
            string url, string dir, CancellationToken ct)
        {
            string key = CacheKey(dir, url);

            lock (AncestryCacheLock)
            {
                if (UuidCache.TryGetValue(key, out AncestryCacheEntry entry) &&
                    !string.IsNullOrWhiteSpace(entry.Uuid) &&
                    (DateTime.UtcNow - entry.Utc).TotalSeconds < CacheTtlSeconds)
                {
                    return new UuidResult { Uuid = entry.Uuid };
                }
            }

            string xml = await SvnRunner.RunAsync(
                    "info --xml --non-interactive " +
                    SvnMergeUrlResolver.EscapeSvnArg(url),
                    dir, false, ct)
                .ConfigureAwait(false);

            string svnError = ExtractSvnError(xml);
            if (!string.IsNullOrEmpty(svnError))
                return new UuidResult { Error = svnError };

            if (string.IsNullOrWhiteSpace(xml))
                return new UuidResult { Error = "Empty output from 'svn info'." };

            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(xml);
                string uuid = doc.SelectSingleNode("info/entry/repository/uuid")
                    ?.InnerText?.Trim();

                if (string.IsNullOrWhiteSpace(uuid))
                    return new UuidResult { Error = "'svn info' did not return a UUID." };

                lock (AncestryCacheLock)
                {
                    PruneCacheLocked(UuidCache);
                    UuidCache[key] = new AncestryCacheEntry
                    {
                        Uuid = uuid,
                        Utc = DateTime.UtcNow
                    };
                }

                return new UuidResult { Uuid = uuid };
            }
            catch (XmlException ex)
            {
                return new UuidResult
                {
                    Error = "Invalid XML from 'svn info': " + ex.Message
                };
            }
        }

        private static async Task<HistoryResult> GetHistoryLineAsync(
            string url, string repoRoot, string dir, CancellationToken ct)
        {
            var result = new HistoryResult();
            string normalizedRoot = (repoRoot ?? string.Empty).Trim().TrimEnd('/');
            string cacheKey = CacheKey(dir, normalizedRoot + "|" + url);

            lock (AncestryCacheLock)
            {
                if (HistoryCache.TryGetValue(cacheKey, out AncestryCacheEntry entry) &&
                    entry.Line != null &&
                    (DateTime.UtcNow - entry.Utc).TotalSeconds < CacheTtlSeconds)
                {
                    result.Line.AddRange(entry.Line);
                    result.Complete = true;
                    return result;
                }
            }

            string currentRepoPath = RepoPathFromUrl(url, normalizedRoot);
            if (currentRepoPath == null)
            {
                result.Error = "URL is outside the repository root: " + url;
                return result;
            }

            long peg = 0;
            var visited = new HashSet<string>(StringComparer.Ordinal);

            for (int hop = 0; hop < MaxHops; hop++)
            {
                ct.ThrowIfCancellationRequested();

                if (currentRepoPath.Length == 0)
                {
                    result.Complete = true;
                    break;
                }

                if (!visited.Add(currentRepoPath + "@" + peg))
                {
                    result.Error = "Cycle detected in copy history at /" + currentRepoPath;
                    break;
                }

                result.Line.Add("/" + currentRepoPath);

                string currentUrl =
                    SvnLayoutResolver.BuildUrl(normalizedRoot, currentRepoPath);
                string target = peg > 0 ? currentUrl + "@" + peg : currentUrl;

                string xml = await SvnRunner.RunAsync(
                        "log --stop-on-copy -v --xml -r 0:HEAD --limit 1 --non-interactive " +
                        SvnMergeUrlResolver.EscapeSvnArg(target),
                        dir, false, ct)
                    .ConfigureAwait(false);

                string svnError = ExtractSvnError(xml);
                if (!string.IsNullOrEmpty(svnError))
                {
                    result.Error = svnError;
                    break;
                }

                if (string.IsNullOrWhiteSpace(xml))
                {
                    result.Error = "Empty output from 'svn log'.";
                    break;
                }

                XmlDocument doc = new XmlDocument { XmlResolver = null };
                try
                {
                    doc.LoadXml(xml);
                }
                catch (XmlException ex)
                {
                    result.Error = "Invalid XML from 'svn log': " + ex.Message;
                    break;
                }

                XmlNode entry = doc.SelectSingleNode("descendant::logentry");
                if (entry == null)
                {
                    result.Error = "'svn log' returned no entry for /" + currentRepoPath;
                    break;
                }

                if (!TryFindCopyFrom(
                        entry,
                        currentRepoPath,
                        out string nextRepoPath,
                        out long nextPeg))
                {
                    result.Complete = true;
                    break;
                }

                if (nextRepoPath.Length == 0)
                {
                    result.Complete = true;
                    break;
                }

                currentRepoPath = nextRepoPath;
                peg = nextPeg;

                if (hop == MaxHops - 1)
                {
                    result.Error =
                        $"History line truncated after {MaxHops} copy hops.";
                }
            }

            // Only complete lines are cached. A transient auth/network
            // failure must not poison ancestry checks for the TTL.
            if (result.Complete && result.Line.Count > 0)
            {
                lock (AncestryCacheLock)
                {
                    PruneCacheLocked(HistoryCache);
                    HistoryCache[cacheKey] = new AncestryCacheEntry
                    {
                        Line = new List<string>(result.Line),
                        Utc = DateTime.UtcNow
                    };
                }
            }

            return result;
        }

        private static bool TryFindCopyFrom(
            XmlNode logEntry,
            string currentRepoPath,
            out string nextRepoPath,
            out long nextPeg)
        {
            nextRepoPath = string.Empty;
            nextPeg = 0;

            XmlNodeList paths = logEntry.SelectNodes("paths/path");
            if (paths == null || paths.Count == 0)
                paths = logEntry.SelectNodes("descendant::path");

            if (paths == null)
                return false;

            string bestChangedPath = null;
            string bestCopyFromPath = null;
            long bestCopyFromRev = 0;

            foreach (XmlNode pathNode in paths)
            {
                string copyFromRaw =
                    pathNode.Attributes?["copyfrom-path"]?.Value;
                string copyFromRevRaw =
                    pathNode.Attributes?["copyfrom-rev"]?.Value;

                if (string.IsNullOrWhiteSpace(copyFromRaw) ||
                    !long.TryParse(
                        copyFromRevRaw,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out long copyFromRev) ||
                    copyFromRev <= 0)
                {
                    continue;
                }

                string changedPath = NormalizeRepoPathText(pathNode.InnerText);

                bool isSelfOrAncestor =
                    changedPath.Length == 0 ||
                    string.Equals(changedPath, currentRepoPath, StringComparison.Ordinal) ||
                    currentRepoPath.StartsWith(
                        changedPath + "/", StringComparison.Ordinal);

                if (!isSelfOrAncestor)
                    continue;

                // The exact copied directory wins; otherwise the longest
                // copied ancestor. A nested copied file must not hijack
                // the branch history line.
                if (bestChangedPath == null ||
                    changedPath.Length > bestChangedPath.Length)
                {
                    bestChangedPath = changedPath;
                    bestCopyFromPath = NormalizeRepoPathText(copyFromRaw);
                    bestCopyFromRev = copyFromRev;
                }
            }

            if (bestChangedPath == null)
                return false;

            string suffix = bestChangedPath.Length == 0
                ? currentRepoPath
                : currentRepoPath.Substring(bestChangedPath.Length).TrimStart('/');

            nextRepoPath = bestCopyFromPath.Length == 0
                ? suffix
                : suffix.Length == 0
                    ? bestCopyFromPath
                    : bestCopyFromPath + "/" + suffix;

            nextPeg = bestCopyFromRev;
            return true;
        }

        private static string RepoPathFromUrl(string url, string repoRoot)
        {
            string cleanUrl = (url ?? string.Empty).Trim().TrimEnd('/');
            string cleanRoot = (repoRoot ?? string.Empty).Trim().TrimEnd('/');

            if (cleanUrl.Length == 0 || cleanRoot.Length == 0)
                return null;

            if (Uri.TryCreate(cleanRoot, UriKind.Absolute, out Uri rootUri) &&
                Uri.TryCreate(cleanUrl, UriKind.Absolute, out Uri urlUri))
            {
                if (!string.Equals(rootUri.Scheme, urlUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(rootUri.Host, urlUri.Host, StringComparison.OrdinalIgnoreCase) ||
                    rootUri.Port != urlUri.Port)
                {
                    return null;
                }

                string rootPath = rootUri.AbsolutePath.TrimEnd('/');
                string urlPath = urlUri.AbsolutePath.TrimEnd('/');

                if (string.Equals(urlPath, rootPath, StringComparison.Ordinal))
                    return string.Empty;

                if (!urlPath.StartsWith(rootPath + "/", StringComparison.Ordinal))
                    return null;

                return NormalizeRepoPathText(
                    urlPath.Substring(rootPath.Length).TrimStart('/'));
            }

            if (string.Equals(cleanUrl, cleanRoot, StringComparison.Ordinal))
                return string.Empty;

            if (!cleanUrl.StartsWith(cleanRoot + "/", StringComparison.Ordinal))
                return null;

            return NormalizeRepoPathText(
                cleanUrl.Substring(cleanRoot.Length).TrimStart('/'));
        }

        private static string NormalizeRepoPathText(string value)
        {
            string path = (value ?? string.Empty)
                .Trim()
                .Replace('\\', '/')
                .Trim('/');

            if (path.Length == 0)
                return string.Empty;

            return string.Join(
                "/",
                path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(segment =>
                    {
                        try
                        {
                            return Uri.UnescapeDataString(segment);
                        }
                        catch
                        {
                            return segment;
                        }
                    }));
        }

        private static bool IsContainerRepoPath(string repoPath, SvnPathSettings s)
        {
            if (string.IsNullOrEmpty(repoPath))
                return true;

            if (string.Equals(repoPath, s.LayoutRootNorm, StringComparison.Ordinal) ||
                string.Equals(repoPath, s.BranchesRepoPath, StringComparison.Ordinal) ||
                string.Equals(repoPath, s.TagsRepoPath, StringComparison.Ordinal) ||
                IsAncestor(repoPath, s.TrunkRepoPath) ||
                IsAncestor(repoPath, s.BranchesRepoPath) ||
                IsAncestor(repoPath, s.TagsRepoPath))
            {
                return true;
            }

            string lastSegment = repoPath.Substring(repoPath.LastIndexOf('/') + 1);
            string branchesLeaf = s.BranchesRepoPath.Split('/').Last();
            string tagsLeaf = s.TagsRepoPath.Split('/').Last();

            return !string.Equals(repoPath, s.TrunkRepoPath, StringComparison.Ordinal) &&
                   (string.Equals(lastSegment, branchesLeaf, StringComparison.Ordinal) ||
                    string.Equals(lastSegment, tagsLeaf, StringComparison.Ordinal));
        }

        private static bool IsDescendantOfTrunk(string repoPath, SvnPathSettings s)
        {
            return IsAncestor(s.TrunkRepoPath, repoPath);
        }

        private static bool IsMeaningfulAncestor(string pathWithSlash, SvnPathSettings s)
        {
            string repoPath = NormalizeRepoPathText(pathWithSlash);

            return repoPath.Length > 0 &&
                   !IsContainerRepoPath(repoPath, s);
        }

        private static bool IsAncestor(string ancestor, string path)
        {
            return !string.IsNullOrEmpty(ancestor) &&
                   !string.IsNullOrEmpty(path) &&
                   path.StartsWith(ancestor + "/", StringComparison.Ordinal);
        }

        private static bool UrlsEqual(string a, string b)
        {
            string left = (a ?? string.Empty).Trim().TrimEnd('/');
            string right = (b ?? string.Empty).Trim().TrimEnd('/');

            if (Uri.TryCreate(left, UriKind.Absolute, out Uri leftUri) &&
                Uri.TryCreate(right, UriKind.Absolute, out Uri rightUri))
            {
                return string.Equals(leftUri.Scheme, rightUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(leftUri.Host, rightUri.Host, StringComparison.OrdinalIgnoreCase) &&
                       leftUri.Port == rightUri.Port &&
                       string.Equals(
                           leftUri.AbsolutePath.TrimEnd('/'),
                           rightUri.AbsolutePath.TrimEnd('/'),
                           StringComparison.Ordinal);
            }

            return string.Equals(left, right, StringComparison.Ordinal);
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

        private static string CacheKey(string dir, string value)
        {
            string normalizedDir = (dir ?? string.Empty)
                .Trim()
                .Replace('\\', '/')
                .TrimEnd('/');

            if (Path.DirectorySeparatorChar == '\\')
                normalizedDir = normalizedDir.ToLowerInvariant();

            return normalizedDir + "|" +
                   (value ?? string.Empty).Trim().TrimEnd('/');
        }

        private static void PruneCacheLocked(
            Dictionary<string, AncestryCacheEntry> cache)
        {
            if (cache.Count < MaxCacheEntries)
                return;

            DateTime now = DateTime.UtcNow;

            foreach (string key in cache
                         .Where(pair => (now - pair.Value.Utc).TotalSeconds >= CacheTtlSeconds)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                cache.Remove(key);
            }

            while (cache.Count >= MaxCacheEntries)
            {
                string oldest = cache
                    .OrderBy(pair => pair.Value.Utc)
                    .Select(pair => pair.Key)
                    .FirstOrDefault();

                if (oldest == null)
                    break;

                cache.Remove(oldest);
            }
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