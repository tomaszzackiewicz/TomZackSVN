using SVN.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

[Serializable]
public class SvnPathSettings
{
    public string RepoRootUrl = "";
    public bool AutoDetectRepoRoot = true;
    public string LayoutRoot = "";
    public string TrunkPath = "trunk";
    public string BranchesPath = "branches";
    public string TagsPath = "tags";
    public string WcAnchorLocalPath = "";
    public string MergeSourcePath = "";

    public string LayoutRootNorm => (LayoutRoot ?? "").Trim().Replace('\\', '/').Trim('/');
    public string TrunkRepoPath => Join(LayoutRootNorm, Def(TrunkPath, "trunk"));
    public string BranchesRepoPath => Join(LayoutRootNorm, Def(BranchesPath, "branches"));
    public string TagsRepoPath => Join(LayoutRootNorm, Def(TagsPath, "tags"));

    public string TrunkUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, TrunkRepoPath);
    public string BranchesUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, BranchesRepoPath);
    public string TagsUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, TagsRepoPath);

    private static readonly Dictionary<string, SvnPathSettings> Cache =
        new Dictionary<string, SvnPathSettings>(StringComparer.OrdinalIgnoreCase);

    private static readonly object CacheLock = new object();
    private const string SessionKey = "";

    private sealed class ResolvedAnchor
    {
        public string Anchor;
        public string Dir;
        public string RepoPath;
        public string TrunkPathOverride;
    }

    private sealed class AnchorCandidateRequest
    {
        public string Anchor;
        public string TrunkPathOverride;
    }

    public static void InvalidateCache()
    {
        lock (CacheLock)
            Cache.Clear();
    }

    public static SvnPathSettings Load() => LoadFor(SVNManager.Instance?.WorkingDir);

    public void Save() => SaveFor(SVNManager.Instance?.WorkingDir);

    public void SaveFor(string workingDir) => SaveForInternal(workingDir, preserveEmptyAnchor: true);

    private void SaveForInternal(string workingDir, bool preserveEmptyAnchor)
    {
        string key = Norm(workingDir);

        // UI potrafi zapisać pusty anchor po Detect. Nie pozwalamy, żeby pusty
        // zapis kasował wcześniej wykryty anchor. Resolver i tak zweryfikuje go
        // przed operacją, więc zachowanie starej wartości jest bezpieczne.
        if (preserveEmptyAnchor && string.IsNullOrWhiteSpace(WcAnchorLocalPath) && key.Length > 0)
        {
            string existingAnchor = null;

            lock (CacheLock)
            {
                if (Cache.TryGetValue(key, out SvnPathSettings cached))
                    existingAnchor = cached.WcAnchorLocalPath;
            }

            if (string.IsNullOrWhiteSpace(existingAnchor))
                existingAnchor = FindProject(key)?.wcAnchorLocalPath;

            if (!string.IsNullOrWhiteSpace(existingAnchor))
                WcAnchorLocalPath = NormalizeAnchor(existingAnchor);
        }

        if (key.Length == 0)
        {
            lock (CacheLock)
                Cache[SessionKey] = Clone();
            return;
        }

        try
        {
            ProjectSettings.UpdateProject(key, WriteTo);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogLine($"<color=#991B1B>[Paths]</color> Failed to save to ProjectSettings: {ex.Message}");
        }

        lock (CacheLock)
            Cache[key] = Clone();
    }

    public void ReadFrom(SVNProject p)
    {
        if (p == null) return;

        RepoRootUrl = p.repoRootUrl ?? "";
        AutoDetectRepoRoot = p.autoDetectRepoRoot;
        LayoutRoot = p.layoutRoot ?? "";
        TrunkPath = Def(p.trunkPath, "trunk");
        BranchesPath = Def(p.branchesPath, "branches");
        TagsPath = Def(p.tagsPath, "tags");
        WcAnchorLocalPath = NormalizeAnchor(p.wcAnchorLocalPath ?? "");
        MergeSourcePath = p.mergeSourcePath ?? "";
    }

    public void WriteTo(SVNProject p)
    {
        if (p == null) return;

        p.repoRootUrl = RepoRootUrl ?? "";
        p.autoDetectRepoRoot = AutoDetectRepoRoot;
        p.layoutRoot = LayoutRootNorm;
        p.trunkPath = Def(TrunkPath, "trunk");
        p.branchesPath = Def(BranchesPath, "branches");
        p.tagsPath = Def(TagsPath, "tags");
        p.wcAnchorLocalPath = NormalizeAnchor(WcAnchorLocalPath ?? "");
        p.mergeSourcePath = MergeSourcePath ?? "";
    }

    public SvnPathSettings Clone() => (SvnPathSettings)MemberwiseClone();

    public string GetOperationDir(string workingDir)
    {
        if (string.IsNullOrWhiteSpace(workingDir))
            throw new SvnPathException("WorkingDir is empty: load a project first.");

        string anchor = NormalizeAnchor(WcAnchorLocalPath);
        if (anchor.Length == 0) return workingDir;

        string workingDirFull = NormalizeDirectoryFullPath(workingDir);
        string full = NormalizeDirectoryFullPath(
            Path.Combine(workingDirFull, anchor.Replace('/', Path.DirectorySeparatorChar)));

        if (!Directory.Exists(full))
            throw new SvnPathException($"WC anchor does not exist: {anchor}");

        if (!IsPathWithin(workingDirFull, full) &&
            !IsPathWithin(full, workingDirFull) &&
            !HasCommonSvnAncestor(workingDirFull, full))
        {
            throw new SvnPathException("WC anchor points outside the working copy tree.");
        }

        if (!Directory.Exists(Path.Combine(full, ".svn")) &&
            !HasCommonSvnAncestor(workingDirFull, full))
        {
            throw new SvnPathException("Neither anchor nor working copy root is an SVN working copy.");
        }

        return full.Replace('\\', '/');
    }

    static SVNProject FindProject(string normalizedWorkingDir)
    {
        if (normalizedWorkingDir.Length == 0) return null;

        try
        {
            List<SVNProject> projects = ProjectSettings.LoadProjects();

            return projects?.Find(p =>
                !string.IsNullOrEmpty(p.workingDir) &&
                string.Equals(Norm(p.workingDir), normalizedWorkingDir, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    public static async Task<SvnPathSettings> LoadForAsync(
        string workingDir,
        CancellationToken token = default)
    {
        SvnPathSettings settings = LoadFor(workingDir);

        if (string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir))
            return settings;

        try
        {
            await settings.ResolveOperationDirAsync(workingDir, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogLine(
                $"<color=#FFAA00>[Paths]</color> WC anchor auto-repair failed: {ex.Message}");
        }

        return settings;
    }

    // Synchronous version only loads saved settings. It does not validate the
    // anchor. Switch and merge must call ResolveOperationDirAsync.
    public static SvnPathSettings LoadFor(string workingDir)
    {
        string key = Norm(workingDir);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out SvnPathSettings cached))
                return cached.Clone();
        }

        SvnPathSettings settings = new SvnPathSettings();
        SVNProject project = FindProject(key);

        if (project != null)
            settings.ReadFrom(project);

        lock (CacheLock)
        {
            if (Cache.TryGetValue(key, out SvnPathSettings cachedAgain))
                return cachedAgain.Clone();

            Cache[key] = settings.Clone();
        }

        return settings;
    }

    // Single source of truth for switch and merge operation directory.
    // The saved WC anchor is only a hint. The real anchor is derived from
    // svn info every time, repaired when empty or invalid, and persisted.
    public async Task<string> ResolveOperationDirAsync(
        string workingDir,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(workingDir))
            throw new SvnPathException("WorkingDir is empty: load a project first.");

        if (!Directory.Exists(workingDir))
            throw new SvnPathException($"Working directory does not exist: '{workingDir}'.");

        token.ThrowIfCancellationRequested();

        string workingDirFull = NormalizeDirectoryFullPath(workingDir);
        SvnWcInfo rootInfo = await ReadWcInfoAsync(workingDirFull, token).ConfigureAwait(false);

        if (rootInfo == null || string.IsNullOrWhiteSpace(rootInfo.Url))
            throw new SvnPathException($"Failed to read SVN working-copy info from '{workingDirFull}'.");

        UpdateRepoRootFromWc(rootInfo);

        string rootRepoPath = DecodeRepoPath(rootInfo.RepoPath);
        string oldAnchor = NormalizeAnchor(WcAnchorLocalPath);

        string allowedRootFull = workingDirFull;
        if (!string.IsNullOrWhiteSpace(rootInfo.WcRootAbsPath) &&
            Directory.Exists(rootInfo.WcRootAbsPath))
        {
            allowedRootFull = NormalizeDirectoryFullPath(rootInfo.WcRootAbsPath);
        }

        ResolvedAnchor resolved = null;

        // Case 1: the working copy itself is trunk, a branch or a tag.
        // Anchor must be empty, even if settings contain a stale value.
        if (IsBranchRootRepoPath(rootRepoPath))
        {
            resolved = new ResolvedAnchor
            {
                Anchor = "",
                Dir = workingDirFull,
                RepoPath = rootRepoPath
            };
        }
        // Case 2: WorkingDir is inside trunk, a branch or a tag.
        // Operation directory is the working-copy root.
        else if (TryGetBranchRootRepoPath(rootRepoPath, TrunkRepoPath, out string containingBranchRoot))
        {
            string wcRoot = rootInfo.WcRootAbsPath?.Trim();
            if (!string.IsNullOrWhiteSpace(wcRoot) && Directory.Exists(wcRoot))
            {
                string wcRootFull = NormalizeDirectoryFullPath(wcRoot);
                resolved = new ResolvedAnchor
                {
                    Anchor = MakeRelativePath(workingDirFull, wcRootFull),
                    Dir = wcRootFull,
                    RepoPath = containingBranchRoot
                };
            }
        }

        // Case 3: container checkout, for example ^/ with trunk, branches and
        // tags subdirectories. A saved anchor is accepted only when svn info
        // proves that it points at a branch root in the same repository.
        if (resolved == null && oldAnchor.Length > 0)
        {
            resolved = await TryResolveAnchorCandidateAsync(
                workingDirFull,
                allowedRootFull,
                rootInfo,
                new AnchorCandidateRequest { Anchor = oldAnchor },
                token).ConfigureAwait(false);
        }

        // Case 4: saved anchor is empty or invalid. Derive it from the layout.
        // For ^/ this is local "trunk". After switching that directory to a
        // branch, its URL is branches/<name>, so it still validates as a
        // branch root and the same local anchor is kept.
        if (resolved == null)
        {
            foreach (AnchorCandidateRequest candidate in GetAutoAnchorCandidates(rootRepoPath))
            {
                token.ThrowIfCancellationRequested();

                resolved = await TryResolveAnchorCandidateAsync(
                    workingDirFull,
                    allowedRootFull,
                    rootInfo,
                    candidate,
                    token).ConfigureAwait(false);

                if (resolved != null)
                    break;
            }
        }

        if (resolved == null)
        {
            string expectedAnchor = MakeRelativeRepoPath(rootRepoPath, TrunkRepoPath);
            string savedInfo = oldAnchor.Length > 0
                ? $"Saved WC anchor '{oldAnchor}' is invalid for this working copy.\n"
                : "";

            throw new SvnPathException(
                $"Working copy '{workingDirFull}' is at '^/{rootRepoPath}' and is not a branch root.\n" +
                savedInfo +
                $"Expected local anchor '{expectedAnchor}' pointing to '^/{TrunkRepoPath}', " +
                "but that directory is missing or is not versioned as the trunk.\n" +
                $"Run 'svn update {TrunkRepoPath}' in the working-copy root or checkout '^/{TrunkRepoPath}' there. " +
                "Switch and merge will not run on the container directory.");
        }

        if (!string.IsNullOrWhiteSpace(resolved.TrunkPathOverride))
            TrunkPath = resolved.TrunkPathOverride;

        bool changed =
            !string.Equals(oldAnchor, resolved.Anchor, StringComparison.Ordinal) ||
            !string.IsNullOrWhiteSpace(resolved.TrunkPathOverride);

        WcAnchorLocalPath = resolved.Anchor;

        if (changed)
        {
            SaveForInternal(workingDir, preserveEmptyAnchor: false);
            SVNLogBridge.LogLine(
                $"<color=green>[Paths]</color> WC anchor auto-repaired: '{oldAnchor}' -> '{resolved.Anchor}' " +
                $"({resolved.Dir.Replace('\\', '/')} @ ^/{resolved.RepoPath})");
        }
        else
        {
            lock (CacheLock)
                Cache[Norm(workingDir)] = Clone();
        }

        return resolved.Dir.Replace('\\', '/');
    }

    private async Task<ResolvedAnchor> TryResolveAnchorCandidateAsync(
        string workingDirFull,
        string allowedRootFull,
        SvnWcInfo rootInfo,
        AnchorCandidateRequest request,
        CancellationToken token)
    {
        if (request == null)
            return null;

        string anchor = NormalizeAnchor(request.Anchor);
        if (anchor.Length == 0)
            return null;

        string dir;
        try
        {
            dir = NormalizeDirectoryFullPath(
                Path.Combine(workingDirFull, anchor.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch
        {
            return null;
        }

        if (!Directory.Exists(dir))
            return null;

        if (!IsPathWithin(allowedRootFull, dir) && !IsPathWithin(dir, workingDirFull))
            return null;

        if (!string.IsNullOrWhiteSpace(request.TrunkPathOverride) && !HasLayoutSiblings(dir))
            return null;

        SvnWcInfo info;
        try
        {
            info = await SvnWcInfo.ReadAsync(dir, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (info == null || string.IsNullOrWhiteSpace(info.Url))
            return null;

        if (!string.IsNullOrWhiteSpace(rootInfo.Uuid) &&
            !string.IsNullOrWhiteSpace(info.Uuid) &&
            !string.Equals(rootInfo.Uuid, info.Uuid, StringComparison.Ordinal))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(rootInfo.RepoRoot) &&
            !string.IsNullOrWhiteSpace(info.RepoRoot) &&
            !string.Equals(
                NormalizeUrlForCompare(rootInfo.RepoRoot),
                NormalizeUrlForCompare(info.RepoRoot),
                StringComparison.Ordinal))
        {
            return null;
        }

        string repoPath = DecodeRepoPath(info.RepoPath);
        string effectiveTrunkRepoPath = string.IsNullOrWhiteSpace(request.TrunkPathOverride)
            ? TrunkRepoPath
            : Join(LayoutRootNorm, request.TrunkPathOverride);

        if (IsBranchRootRepoPath(repoPath, effectiveTrunkRepoPath))
        {
            return new ResolvedAnchor
            {
                Anchor = anchor,
                Dir = dir,
                RepoPath = repoPath,
                TrunkPathOverride = request.TrunkPathOverride
            };
        }

        // Saved anchor points inside a branch, for example trunk/Assets.
        // Normalize it up to the branch root instead of failing.
        if (TryGetBranchRootRepoPath(repoPath, effectiveTrunkRepoPath, out string branchRoot))
        {
            int extraSegments = SplitRepoPath(repoPath).Length - SplitRepoPath(branchRoot).Length;
            string[] anchorSegments = anchor.Split('/');

            if (extraSegments > 0 && anchorSegments.Length > extraSegments)
            {
                string parentAnchor = string.Join(
                    "/",
                    anchorSegments.Take(anchorSegments.Length - extraSegments));

                if (parentAnchor.Length > 0)
                {
                    return await TryResolveAnchorCandidateAsync(
                        workingDirFull,
                        allowedRootFull,
                        rootInfo,
                        new AnchorCandidateRequest
                        {
                            Anchor = parentAnchor,
                            TrunkPathOverride = request.TrunkPathOverride
                        },
                        token).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    private List<AnchorCandidateRequest> GetAutoAnchorCandidates(string rootRepoPath)
    {
        var result = new List<AnchorCandidateRequest>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddAutoCandidate(
            result,
            seen,
            MakeRelativeRepoPath(rootRepoPath, TrunkRepoPath),
            null);

        // Only as a conservative fallback for repositories using main or master
        // while settings still contain the default trunk. The candidate must
        // also have branches and tags siblings, checked during validation.
        if (string.Equals(Def(TrunkPath, "trunk"), "trunk", StringComparison.Ordinal))
        {
            foreach (string name in new[] { "main", "master" })
            {
                AddAutoCandidate(
                    result,
                    seen,
                    MakeRelativeRepoPath(rootRepoPath, Join(LayoutRootNorm, name)),
                    name);
            }
        }

        return result;
    }

    private static void AddAutoCandidate(
        List<AnchorCandidateRequest> result,
        HashSet<string> seen,
        string anchor,
        string trunkPathOverride)
    {
        string normalized = NormalizeAnchor(anchor);
        if (normalized.Length == 0)
            return;

        string key = normalized + "|" + (trunkPathOverride ?? "");
        if (!seen.Add(key))
            return;

        result.Add(new AnchorCandidateRequest
        {
            Anchor = normalized,
            TrunkPathOverride = trunkPathOverride
        });
    }

    private bool HasLayoutSiblings(string candidateDir)
    {
        string parent = Directory.GetParent(candidateDir)?.FullName;
        if (string.IsNullOrWhiteSpace(parent))
            return false;

        string branchesDir = Path.Combine(
            parent,
            Def(BranchesPath, "branches").Replace('/', Path.DirectorySeparatorChar));

        string tagsDir = Path.Combine(
            parent,
            Def(TagsPath, "tags").Replace('/', Path.DirectorySeparatorChar));

        return Directory.Exists(branchesDir) && Directory.Exists(tagsDir);
    }

    private void UpdateRepoRootFromWc(SvnWcInfo wc)
    {
        if (wc == null || string.IsNullOrWhiteSpace(wc.RepoRoot))
            return;

        if (AutoDetectRepoRoot || string.IsNullOrWhiteSpace(RepoRootUrl))
            RepoRootUrl = wc.RepoRoot.Trim().TrimEnd('/');
    }

    private static async Task<SvnWcInfo> ReadWcInfoAsync(string dir, CancellationToken token)
    {
        try
        {
            return await SvnWcInfo.ReadAsync(dir, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SvnPathException($"Failed to read 'svn info' in '{dir}': {ex.Message}");
        }
    }

    private bool IsBranchRootRepoPath(string repoPath) =>
        IsBranchRootRepoPath(repoPath, TrunkRepoPath);

    private bool IsBranchRootRepoPath(string repoPath, string trunkRepoPath)
    {
        string path = NormalizeRepoPath(repoPath);
        if (path.Length == 0)
            return false;

        return string.Equals(path, trunkRepoPath, StringComparison.Ordinal) ||
               IsDirectChildRepoPath(path, BranchesRepoPath) ||
               IsDirectChildRepoPath(path, TagsRepoPath);
    }

    private bool TryGetBranchRootRepoPath(
        string repoPath,
        string trunkRepoPath,
        out string branchRoot)
    {
        branchRoot = null;
        string path = NormalizeRepoPath(repoPath);
        if (path.Length == 0)
            return false;

        if (string.Equals(path, trunkRepoPath, StringComparison.Ordinal) ||
            path.StartsWith(trunkRepoPath + "/", StringComparison.Ordinal))
        {
            branchRoot = trunkRepoPath;
            return true;
        }

        if (TryGetDirectChildRoot(path, BranchesRepoPath, out branchRoot))
            return true;

        if (TryGetDirectChildRoot(path, TagsRepoPath, out branchRoot))
            return true;

        return false;
    }

    private static bool IsDirectChildRepoPath(string path, string parent)
    {
        return TryGetDirectChildRoot(path, parent, out string branchRoot) &&
               string.Equals(path, branchRoot, StringComparison.Ordinal);
    }

    private static bool TryGetDirectChildRoot(string path, string parent, out string branchRoot)
    {
        branchRoot = null;

        if (string.IsNullOrEmpty(parent) ||
            !path.StartsWith(parent + "/", StringComparison.Ordinal))
        {
            return false;
        }

        string remainder = path.Substring(parent.Length + 1);
        if (remainder.Length == 0)
            return false;

        string first = remainder.Split('/')[0];
        if (first.Length == 0)
            return false;

        branchRoot = parent + "/" + first;
        return true;
    }

    private static string NormalizeAnchor(string anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor))
            return "";

        string[] parts = anchor.Trim().Replace('\\', '/')
            .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

        var kept = new List<string>();
        foreach (string part in parts)
        {
            if (part == ".")
                continue;
            kept.Add(part);
        }

        return string.Join("/", kept);
    }

    private static string DecodeRepoPath(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
            return "";

        string[] parts = repoPath.Trim().Trim('/')
            .Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < parts.Length; i++)
        {
            try { parts[i] = Uri.UnescapeDataString(parts[i]); }
            catch (UriFormatException) { }
        }

        return string.Join("/", parts);
    }

    private static string NormalizeRepoPath(string repoPath) =>
        (repoPath ?? "").Trim().Trim('/');

    private static string[] SplitRepoPath(string repoPath)
    {
        string path = NormalizeRepoPath(repoPath);
        return path.Length == 0
            ? Array.Empty<string>()
            : path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
    }

    private static string MakeRelativeRepoPath(string fromRepoPath, string toRepoPath)
    {
        string[] fromParts = SplitRepoPath(fromRepoPath);
        string[] toParts = SplitRepoPath(toRepoPath);

        int common = 0;
        while (common < fromParts.Length &&
               common < toParts.Length &&
               string.Equals(fromParts[common], toParts[common], StringComparison.Ordinal))
        {
            common++;
        }

        var parts = new List<string>();
        for (int i = common; i < fromParts.Length; i++)
            parts.Add("..");
        for (int i = common; i < toParts.Length; i++)
            parts.Add(toParts[i]);

        return string.Join("/", parts);
    }

    private static string NormalizeDirectoryFullPath(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        string trimmed = full.TrimEnd('\\', '/');
        return trimmed.Length < root.Length ? root : trimmed;
    }

    private static bool IsPathWithin(string parent, string child)
    {
        if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(child))
            return false;

        string parentTrimmed = parent.TrimEnd('\\', '/');
        string childTrimmed = child.TrimEnd('\\', '/');

        if (string.Equals(parentTrimmed, childTrimmed, StringComparison.OrdinalIgnoreCase))
            return true;

        return childTrimmed.StartsWith(
                   parentTrimmed + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase) ||
               childTrimmed.StartsWith(
                   parentTrimmed + Path.AltDirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCommonSvnAncestor(string first, string second)
    {
        string common = first;

        while (!IsPathWithin(common, second))
        {
            DirectoryInfo parent = Directory.GetParent(common);
            if (parent == null)
                return false;
            common = parent.FullName;
        }

        while (!string.IsNullOrEmpty(common))
        {
            if (Directory.Exists(Path.Combine(common, ".svn")))
                return true;

            DirectoryInfo parent = Directory.GetParent(common);
            if (parent == null)
                break;
            common = parent.FullName;
        }

        return false;
    }

    private static string MakeRelativePath(string fromDir, string toDir)
    {
        string[] fromParts = NormalizeDirectoryFullPath(fromDir)
            .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

        string[] toParts = NormalizeDirectoryFullPath(toDir)
            .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);

        int common = 0;
        while (common < fromParts.Length &&
               common < toParts.Length &&
               string.Equals(fromParts[common], toParts[common], StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        var parts = new List<string>();
        for (int i = common; i < fromParts.Length; i++)
            parts.Add("..");
        for (int i = common; i < toParts.Length; i++)
            parts.Add(toParts[i]);

        return string.Join("/", parts);
    }

    private static string NormalizeUrlForCompare(string url)
    {
        string value = (url ?? "").Trim().TrimEnd('/');
        int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
            return value;

        int pathStart = value.IndexOf('/', schemeEnd + 3);
        if (pathStart < 0)
            return value.ToLowerInvariant();

        return value.Substring(0, pathStart).ToLowerInvariant() +
               value.Substring(pathStart);
    }

    static string Norm(string path) =>
        string.IsNullOrEmpty(path) ? "" : path.Replace("\\", "/").TrimEnd('/');

    static string Def(string v, string fallback) =>
        string.IsNullOrWhiteSpace(v) ? fallback : v.Trim().Trim('/');

    static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : $"{a}/{b}";
}