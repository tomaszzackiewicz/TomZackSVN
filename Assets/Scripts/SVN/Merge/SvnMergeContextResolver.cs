using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SVN.Core
{
    /// <summary>
    /// Resolves path context from SvnPathSettings (Settings UI) and the
    /// working copy itself. The WC is the source of truth for repo root,
    /// current URL and UUID.
    /// </summary>
    internal static class SvnMergeContextResolver
    {
        private sealed class RemotePathCheckResult
        {
            internal string RepoPath = string.Empty;
            internal bool Exists;
            internal string Error = string.Empty;
        }

        // Sync compatibility only. NEVER falls back to the container
        // WorkingDir: empty anchor returns null, callers must use async.
        internal static string ResolveOpDir(SVNMerge merge)
        {
            string workingDir = GetWorkingDir(merge);
            if (workingDir == null)
                return null;

            try
            {
                SvnPathSettings paths = SvnPathSettings.LoadFor(workingDir);

                if (paths == null ||
                    string.IsNullOrWhiteSpace(paths.WcAnchorLocalPath))
                {
                    return null;
                }

                string opDir = paths.GetOperationDir(workingDir);

                if (string.IsNullOrWhiteSpace(opDir) ||
                    !Directory.Exists(opDir) ||
                    PathsEqual(opDir, workingDir))
                {
                    return null;
                }

                return opDir.Trim();
            }
            catch (Exception ex)
            {
                merge.LogWarning(
                    $"[Paths] Failed to use saved anchor ({ex.Message}). " +
                    "No fallback to WorkingDir.");
                return null;
            }
        }

        internal static async Task<string> ResolveOpDirAsync(
            SVNMerge merge,
            CancellationToken token)
        {
            string workingDir = GetWorkingDir(merge);
            if (workingDir == null)
            {
                throw new SvnPathException(
                    "SVN Manager / WorkingDir is not initialized.");
            }

            SvnPathSettings paths = await LoadPathsAsync(workingDir, token)
                .ConfigureAwait(false);

            return await ResolveOperationDirAsync(paths, workingDir, token)
                .ConfigureAwait(false);
        }

        internal static async Task<SvnMergeContext> ResolveAsync(
            SVNMerge merge,
            CancellationToken token)
        {
            string workingDir = GetWorkingDir(merge);
            if (workingDir == null)
            {
                throw new SvnPathException(
                    "SVN Manager / WorkingDir is not initialized.");
            }

            // Same settings instance for anchor resolution and context:
            // ctx.Paths can no longer carry a stale empty anchor.
            SvnPathSettings paths = await LoadPathsAsync(workingDir, token)
                .ConfigureAwait(false);

            string opDir = await ResolveOperationDirAsync(paths, workingDir, token)
                .ConfigureAwait(false);

            SvnWcInfo wc;

            try
            {
                wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SvnPathException ex)
            {
                throw new SvnPathException(
                    $"Failed to read 'svn info' in '{opDir}': {ex.Message}", ex);
            }
            catch (Exception ex)
            {
                throw new SvnPathException(
                    $"Failed to read 'svn info' in '{opDir}': {ex.Message}", ex);
            }

            if (wc == null || wc.IsContainerCheckout(paths))
            {
                throw new SvnPathException(
                    "Operation directory is a container checkout ('" +
                    (wc?.RelativeUrl ?? "unknown") + "', " + opDir +
                    "), not a branch root. Auto-anchor did not resolve it.");
            }

            if (IsDescendantOfTrunk(wc.RepoPath, paths))
            {
                throw new SvnPathException(
                    "Operation directory is a subfolder of trunk ('" +
                    wc.RelativeUrl + "', " + opDir +
                    "), not an operation root.");
            }

            if (string.IsNullOrWhiteSpace(wc.Url))
                throw new SvnPathException("Failed to determine working copy URL.");

            // Working copy is the source of truth for repository root.
            string repoRoot = !string.IsNullOrWhiteSpace(wc.RepoRoot)
                ? wc.RepoRoot.Trim().TrimEnd('/')
                : (paths.RepoRootUrl ?? string.Empty).Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                try
                {
                    repoRoot = (await merge.GetRepoRootSafeAsync(token)
                                    .ConfigureAwait(false))
                               ?.Trim().TrimEnd('/');
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new SvnPathException(
                        "Failed to determine repository root: " + ex.Message, ex);
                }
            }

            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new SvnPathException("Repository root is unknown.");

            string repoPathFromUrl = RepoPathFromUrl(wc.Url, repoRoot);

            if (repoPathFromUrl == null ||
                !string.Equals(repoPathFromUrl, wc.RepoPath, StringComparison.Ordinal))
            {
                throw new SvnPathException(
                    "Working-copy URL does not match repository root.\n" +
                    "  WC URL   : " + wc.Url + "\n" +
                    "  Repo root: " + repoRoot + "\n" +
                    "  WC path  : " + wc.RepoPath);
            }

            // In-memory only: SvnAncestryGate builds the source URL from
            // settings, so it must see the WC-verified repo root.
            paths.RepoRootUrl = repoRoot;

            return new SvnMergeContext
            {
                Paths = paths,
                OpDir = opDir,
                RepoRoot = repoRoot,
                TrunkUrl = SvnLayoutResolver.BuildUrl(repoRoot, paths.TrunkRepoPath),
                CurrentUrl = wc.Url.Trim().TrimEnd('/'),
                SourceRepoPath = string.Empty,
                SourceUrl = string.Empty,
                Wc = wc
            };
        }

        internal static async Task<string> ResolveSourceRepoPathAsync(
            SVNMerge merge,
            SvnMergeContext ctx,
            string sourceInput,
            CancellationToken token)
        {
            if (ctx == null)
                throw new SvnPathException("Merge context is missing.");

            if (ctx.Paths == null)
                throw new SvnPathException("Path settings are missing in merge context.");

            if (string.IsNullOrWhiteSpace(ctx.RepoRoot))
                throw new SvnPathException("Repository root is missing in merge context.");

            if (string.IsNullOrWhiteSpace(ctx.OpDir) ||
                !Directory.Exists(ctx.OpDir))
            {
                throw new SvnPathException(
                    "Operation directory is unavailable: '" + ctx.OpDir + "'.");
            }

            if (string.IsNullOrWhiteSpace(sourceInput))
            {
                throw new SvnPathException(
                    "No merge source selected (dropdown / Source input is empty).");
            }

            string trimmedInput = sourceInput.Trim();

            List<string> candidates = SvnLayoutResolver
                .GetBareNameCandidates(trimmedInput, ctx.Paths)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (candidates.Count == 0)
                throw new SvnPathException($"Could not resolve merge source '{trimmedInput}'.");

            foreach (string candidate in candidates)
                ValidateSourceCandidate(candidate, ctx);

            RemotePathCheckResult[] checks = await Task.WhenAll(
                    candidates.Select(candidate =>
                        CheckRemotePathAsync(candidate, ctx, token)))
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            List<string> existing = checks
                .Where(check => check.Exists)
                .Select(check => check.RepoPath)
                .ToList();

            List<RemotePathCheckResult> failed = checks
                .Where(check => !string.IsNullOrWhiteSpace(check.Error))
                .ToList();

            if (existing.Count == 1 && failed.Count == 0)
                return RememberSource(ctx, existing[0]);

            if (existing.Count > 1)
            {
                throw new SvnPathException(
                    $"Name '{trimmedInput}' is ambiguous. Enter a full repo-relative path:\n" +
                    string.Join("\n", existing.Select(p => "  " + p)));
            }

            if (failed.Count > 0)
            {
                throw new SvnPathException(
                    $"Could not verify merge source '{trimmedInput}':\n" +
                    string.Join("\n", failed.Select(check =>
                        "  " + check.RepoPath + ": " + check.Error)));
            }

            throw new SvnPathException(
                $"Could not find '{trimmedInput}'. Checked paths:\n" +
                string.Join("\n", candidates.Select(p => "  " + p)) +
                "\nEnter a full repo-relative path (e.g., 'branches/New') or fix Layout in Settings.");
        }

        private static string RememberSource(SvnMergeContext ctx, string repoPath)
        {
            ctx.SourceRepoPath = repoPath;
            ctx.SourceUrl = SvnLayoutResolver.BuildUrl(ctx.RepoRoot, repoPath);
            return repoPath;
        }

        private static void ValidateSourceCandidate(
            string candidate,
            SvnMergeContext ctx)
        {
            if (IsContainerRepoPath(candidate, ctx.Paths))
            {
                throw new SvnPathException(
                    $"Merge source '{candidate}' is a container, not a trunk/branch/tag root.");
            }

            if (IsDescendantOfTrunk(candidate, ctx.Paths))
            {
                throw new SvnPathException(
                    $"Merge source '{candidate}' is a subfolder of trunk, not an operation root.");
            }

            if (!string.IsNullOrWhiteSpace(ctx.Wc?.RepoPath) &&
                string.Equals(candidate, ctx.Wc.RepoPath, StringComparison.Ordinal))
            {
                throw new SvnPathException(
                    "Merge source and working copy are the same repository path.");
            }
        }

        private static async Task<RemotePathCheckResult> CheckRemotePathAsync(
            string repoPath,
            SvnMergeContext ctx,
            CancellationToken token)
        {
            var result = new RemotePathCheckResult { RepoPath = repoPath };
            string url = SvnLayoutResolver.BuildUrl(ctx.RepoRoot, repoPath);

            string output;

            try
            {
                output = await SvnRunner.RunAsync(
                        "info --xml --non-interactive " +
                        SvnMergeUrlResolver.EscapeSvnArg(url),
                        ctx.OpDir,
                        false,
                        token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }

            string svnError = ExtractSvnError(output);

            if (!string.IsNullOrEmpty(svnError))
            {
                if (IsPathNotFoundError(svnError))
                    return result;

                result.Error = svnError;
                return result;
            }

            string xml = ExtractXml(output);

            if (string.IsNullOrWhiteSpace(xml))
            {
                result.Error = "Empty output from 'svn info'.";
                return result;
            }

            try
            {
                var document = new XmlDocument { XmlResolver = null };
                document.LoadXml(xml);

                XmlNode entry = document.SelectSingleNode("info/entry");

                if (entry == null)
                {
                    result.Error = "'svn info' returned no entry.";
                    return result;
                }

                string kind = entry.Attributes?["kind"]?.Value;

                if (!string.IsNullOrWhiteSpace(kind) &&
                    !string.Equals(kind, "dir", StringComparison.OrdinalIgnoreCase))
                {
                    result.Error = "Path exists but is not a directory.";
                    return result;
                }

                string entryUrl = entry.SelectSingleNode("url")?.InnerText?.Trim();

                if (!string.IsNullOrWhiteSpace(entryUrl) &&
                    !UrlsEqual(entryUrl, url))
                {
                    result.Error =
                        "'svn info' returned a different URL: " + entryUrl;
                    return result;
                }

                result.Exists = true;
                return result;
            }
            catch (XmlException ex)
            {
                result.Error = "Invalid XML from 'svn info': " + ex.Message;
                return result;
            }
        }

        internal static async Task<bool> RepositoriesMatchAsync(
            SvnMergeContext ctx,
            string sourceUrl,
            CancellationToken token)
        {
            if (ctx == null ||
                string.IsNullOrWhiteSpace(ctx.OpDir) ||
                !Directory.Exists(ctx.OpDir) ||
                string.IsNullOrWhiteSpace(sourceUrl))
            {
                return false;
            }

            string currentUuid = ctx.Wc?.Uuid?.Trim();

            if (!IsUuid(currentUuid))
            {
                currentUuid = await ReadUuidAsync(
                        "info --non-interactive --show-item repos-uuid",
                        ctx.OpDir,
                        token)
                    .ConfigureAwait(false);
            }

            string sourceUuid = await ReadUuidAsync(
                    "info --non-interactive " +
                    SvnMergeUrlResolver.EscapeSvnArg(sourceUrl.Trim()) +
                    " --show-item repos-uuid",
                    ctx.OpDir,
                    token)
                .ConfigureAwait(false);

            return IsUuid(currentUuid) &&
                   IsUuid(sourceUuid) &&
                   string.Equals(
                       currentUuid, sourceUuid,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static async Task<string> ReadUuidAsync(
            string command,
            string opDir,
            CancellationToken token)
        {
            string output;

            try
            {
                output = await SvnRunner.RunAsync(
                        command, opDir, false, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }

            if (!string.IsNullOrEmpty(ExtractSvnError(output)))
                return null;

            foreach (string line in (output ?? string.Empty).Split(
                         new[] { '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();

                if (IsUuid(trimmed))
                    return trimmed;
            }

            return null;
        }

        internal static string RepoPathFromUrl(string url, string repoRoot)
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

        internal static string ComputeSourcePathPrefix(string sourceUrl, string repoRoot)
        {
            string repoPath = RepoPathFromUrl(sourceUrl, repoRoot);
            return string.IsNullOrWhiteSpace(repoPath)
                ? null
                : "/" + repoPath.Trim('/');
        }

        internal static string TryFindWcRoot(string startDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(startDir))
                    return null;

                string current = Path.GetFullPath(startDir.Trim());

                if (File.Exists(current))
                    current = Path.GetDirectoryName(current);
                else if (!Directory.Exists(current))
                    return null;

                while (!string.IsNullOrWhiteSpace(current))
                {
                    if (Directory.Exists(Path.Combine(current, ".svn")))
                        return current.Replace('\\', '/');

                    DirectoryInfo parent = Directory.GetParent(current);
                    if (parent == null)
                        break;

                    current = parent.FullName;
                }
            }
            catch
            {
            }

            return null;
        }

        private static string GetWorkingDir(SVNMerge merge)
        {
            if (merge?.SVNManager == null ||
                string.IsNullOrWhiteSpace(merge.SVNManager.WorkingDir))
            {
                return null;
            }

            return merge.SVNManager.WorkingDir.Trim();
        }

        private static async Task<SvnPathSettings> LoadPathsAsync(
            string workingDir,
            CancellationToken token)
        {
            SvnPathSettings paths;

            try
            {
                paths = await SvnPathSettings
                    .LoadForAsync(workingDir, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SvnPathException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new SvnPathException(
                    "Failed to load path settings: " + ex.Message, ex);
            }

            if (paths == null)
                throw new SvnPathException("Failed to load path settings.");

            return paths;
        }

        private static async Task<string> ResolveOperationDirAsync(
            SvnPathSettings paths,
            string workingDir,
            CancellationToken token)
        {
            string opDir;

            try
            {
                opDir = await paths
                    .ResolveOperationDirAsync(workingDir, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SvnPathException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // No fallback to WorkingDir: running revert/switch/merge
                // in the container is worse than aborting.
                throw new SvnPathException(
                    $"Failed to resolve WC anchor: {ex.Message}", ex);
            }

            if (string.IsNullOrWhiteSpace(opDir) ||
                !Directory.Exists(opDir))
            {
                throw new SvnPathException(
                    "Could not resolve WC anchor / operation directory: '" +
                    opDir + "'.");
            }

            return opDir.Trim();
        }

        private static bool IsContainerRepoPath(
            string repoPath,
            SvnPathSettings paths)
        {
            if (string.IsNullOrEmpty(repoPath))
                return true;

            if (string.Equals(repoPath, paths.LayoutRootNorm, StringComparison.Ordinal) ||
                string.Equals(repoPath, paths.BranchesRepoPath, StringComparison.Ordinal) ||
                string.Equals(repoPath, paths.TagsRepoPath, StringComparison.Ordinal) ||
                IsAncestor(repoPath, paths.TrunkRepoPath) ||
                IsAncestor(repoPath, paths.BranchesRepoPath) ||
                IsAncestor(repoPath, paths.TagsRepoPath))
            {
                return true;
            }

            string lastSegment = repoPath.Substring(repoPath.LastIndexOf('/') + 1);
            string branchesLeaf = paths.BranchesRepoPath.Split('/').Last();
            string tagsLeaf = paths.TagsRepoPath.Split('/').Last();

            return !string.Equals(repoPath, paths.TrunkRepoPath, StringComparison.Ordinal) &&
                   (string.Equals(lastSegment, branchesLeaf, StringComparison.Ordinal) ||
                    string.Equals(lastSegment, tagsLeaf, StringComparison.Ordinal));
        }

        private static bool IsDescendantOfTrunk(
            string repoPath,
            SvnPathSettings paths)
        {
            return IsAncestor(paths.TrunkRepoPath, repoPath);
        }

        private static bool IsAncestor(string ancestor, string path)
        {
            return !string.IsNullOrEmpty(ancestor) &&
                   !string.IsNullOrEmpty(path) &&
                   path.StartsWith(ancestor + "/", StringComparison.Ordinal);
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

        private static bool IsUuid(string value)
        {
            return !string.IsNullOrWhiteSpace(value) &&
                   Guid.TryParse(value.Trim(), out _);
        }

        private static bool IsPathNotFoundError(string svnError)
        {
            return svnError.IndexOf("E160013", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   svnError.IndexOf("E170000", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   svnError.IndexOf("path not found", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   svnError.IndexOf("doesn't exist", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   svnError.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractXml(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return string.Empty;

            int start = output.IndexOf('<');
            int end = output.LastIndexOf('>');

            return start >= 0 && end > start
                ? output.Substring(start, end - start + 1)
                : string.Empty;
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