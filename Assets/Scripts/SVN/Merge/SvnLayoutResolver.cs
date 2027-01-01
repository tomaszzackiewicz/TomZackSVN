using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SVN.Core
{
    /// <summary>
    /// Single source of truth for repository layout.
    ///
    /// Default convention (unchanged): trunk is exactly TrunkRepoPath,
    /// a branch is exactly one segment under BranchesRepoPath and a tag
    /// is exactly one segment under TagsRepoPath.
    ///
    /// AdditionalBranchPatterns / AdditionalTagPatterns extend that
    /// convention without replacing it. Patterns are repo paths relative
    /// to LayoutRoot, separated by ';' or new lines. '*' matches exactly
    /// one path segment; a pattern without '*' is one exact root.
    /// Examples:
    ///   branches/feature/*   -> branches/feature/New is a branch root,
    ///                           branches/feature itself is a container
    ///   hotfixes/*           -> hotfixes/123 is a branch root
    ///   shelves/*/*          -> shelves/team/New is a branch root
    ///   experiments/New      -> exactly that path is a branch root
    ///
    /// When patterns overlap, the longer / more literal pattern wins.
    /// That is what makes "branches/feature" a container instead of a
    /// branch once "branches/feature/*" is configured, while every
    /// other "branches/&lt;name&gt;" stays a branch.
    /// </summary>
    public static class SvnLayoutResolver
    {
        private static readonly Regex SchemeRx = new Regex(
            @"^[a-zA-Z][a-zA-Z0-9+.\-]*://",
            RegexOptions.Compiled);

        private const int MaxPatternSegments = 8;
        private const int MaxPatternWildcards = 4;

        public enum RepoPathKind
        {
            OutsideLayout,
            Container,
            Trunk,
            Branch,
            Tag,
            TrunkSubfolder,
            BranchSubfolder,
            TagSubfolder
        }

        private sealed class LayoutPattern
        {
            public RepoPathKind Kind;
            public string RepoPattern;
            public string[] Segments;
            public int LiteralCount;
            public int WildcardCount;
        }

        public static bool TryNormalizeRepoPath(
            string raw,
            out string path,
            out string error)
        {
            path = null;
            error = null;

            string p = (raw ?? string.Empty)
                .Trim()
                .Replace('\\', '/');

            if (p.Length == 0)
            {
                error = "Path is empty.";
                return false;
            }

            if (SchemeRx.IsMatch(p) ||
                p.StartsWith("^/", StringComparison.Ordinal))
            {
                error =
                    "Provide a repo-relative path (e.g. 'branches/New'), " +
                    "not a full URL.";
                return false;
            }

            if (p.Any(c =>
                    c == '"' ||
                    c == '\'' ||
                    c == '@' ||
                    c == ':' ||
                    char.IsControl(c)))
            {
                error =
                    "Path contains invalid characters " +
                    "(peg revision, quote or control character).";
                return false;
            }

            string[] segments = p.Split(
                new[] { '/' },
                StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0)
            {
                error = "Path is empty.";
                return false;
            }

            if (segments.Any(s => s == "." || s == ".."))
            {
                error = "Path must not contain '.' or '..' segments.";
                return false;
            }

            if (segments.Any(s => s != s.Trim()))
            {
                error =
                    "Path segments must not start or end with whitespace.";
                return false;
            }

            p = string.Join("/", segments);

            if (p.StartsWith("-", StringComparison.Ordinal))
            {
                error = "Path must not start with '-'.";
                return false;
            }

            path = p;
            return true;
        }

        public static string BuildUrl(string repoRoot, string repoPath)
        {
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                throw new SvnPathException(
                    "RepoRootUrl is not set (use Detect in Path Settings).");
            }

            string root = TrimUrl(repoRoot);
            string path = (repoPath ?? string.Empty).Trim().Trim('/');

            if (path.Length == 0)
                return root;

            string escapedPath = string.Join(
                "/",
                path.Split(
                        new[] { '/' },
                        StringSplitOptions.RemoveEmptyEntries)
                    // Unescape first: an already escaped segment
                    // ("My%20Branch") must not become "My%2520Branch".
                    .Select(segment => Uri.EscapeDataString(
                        Uri.UnescapeDataString(segment))));

            return $"{root}/{escapedPath}";
        }

        // -------------------------------------------------------------
        // Effective patterns / validation (Settings UI + discovery)
        // -------------------------------------------------------------

        public static List<string> GetEffectiveBranchPatterns(
            SvnPathSettings s)
        {
            return GetEffectivePatterns(s, RepoPathKind.Branch);
        }

        public static List<string> GetEffectiveTagPatterns(
            SvnPathSettings s)
        {
            return GetEffectivePatterns(s, RepoPathKind.Tag);
        }

        private static List<string> GetEffectivePatterns(
            SvnPathSettings s,
            RepoPathKind kind)
        {
            if (s == null)
                return new List<string>();

            ParsePatterns(s, out List<LayoutPattern> patterns, out _);

            return patterns
                .Where(p => p.Kind == kind)
                .Select(p => p.RepoPattern)
                .ToList();
        }

        public static bool TryValidateLayoutPatterns(
            SvnPathSettings s,
            out string error)
        {
            error = null;

            if (s == null)
            {
                error = "Path settings are missing.";
                return false;
            }

            ParsePatterns(s, out _, out error);
            return string.IsNullOrEmpty(error);
        }

        public static string GetLayoutSignature(SvnPathSettings s)
        {
            if (s == null)
                return string.Empty;

            return string.Join(
                "|",
                s.LayoutRootNorm,
                s.TrunkRepoPath,
                string.Join(";", GetEffectiveBranchPatterns(s)),
                string.Join(";", GetEffectiveTagPatterns(s)),
                (s.AdditionalBranchPatterns ?? string.Empty).Trim(),
                (s.AdditionalTagPatterns ?? string.Empty).Trim(),
                (s.MergeSourcePath ?? string.Empty).Trim());
        }

        public static string GetLayoutRelativePath(
            string repoPath,
            SvnPathSettings s)
        {
            return s == null
                ? (repoPath ?? string.Empty).Trim('/')
                : StripLayoutRoot(repoPath, s);
        }

        public static string GetDisplayNameForRoot(
            string repoPath,
            SvnPathSettings s)
        {
            RepoPathKind kind = ClassifyRepoPath(
                repoPath, s, out string rootName);

            if (kind == RepoPathKind.Trunk ||
                kind == RepoPathKind.Branch ||
                kind == RepoPathKind.Tag)
            {
                return rootName;
            }

            return GetLayoutRelativePath(repoPath, s);
        }

        /// <summary>
        /// Target path for creating a branch/tag. Unlike switch/merge
        /// resolution this does not check existence. A bare name keeps
        /// the old default (branches/&lt;name&gt; or tags/&lt;name&gt;);
        /// an explicit display path such as "feature/New",
        /// "hotfixes/123" or "shelves/team/New" is accepted only when
        /// a configured pattern classifies it as that kind of root.
        /// </summary>
        public static string ResolveCreateTargetRepoPath(
            string input,
            SvnPathSettings s,
            bool isTag)
        {
            List<string> candidates = GetSwitchCandidates(input, s, isTag)
                .Where(candidate =>
                    ClassifyRepoPath(candidate, s, out _) ==
                    (isTag ? RepoPathKind.Tag : RepoPathKind.Branch))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (candidates.Count == 1)
                return candidates[0];

            string trimmed = (input ?? string.Empty).Trim().Trim('/');

            if (!trimmed.Contains("/"))
            {
                string preferred = Join(
                    isTag ? s.TagsRepoPath : s.BranchesRepoPath,
                    trimmed);

                if (candidates.Contains(preferred))
                    return preferred;
            }

            throw new SvnPathException(
                $"'{input?.Trim()}' is ambiguous as a " +
                $"{(isTag ? "tag" : "branch")} target. " +
                "Enter a full repo-relative path:\n" +
                string.Join("\n", candidates.Select(c => "  " + c)));
        }

        public static string DescribeLayout(SvnPathSettings s)
        {
            if (s == null)
                return "layout settings are missing";

            return
                $"trunk='{StripLayoutRoot(s.TrunkRepoPath, s)}', " +
                $"branch patterns='{string.Join("; ", GetEffectiveBranchPatterns(s).Select(p => StripLayoutRoot(p, s)))}', " +
                $"tag patterns='{string.Join("; ", GetEffectiveTagPatterns(s).Select(p => StripLayoutRoot(p, s)))}'";
        }

        // -------------------------------------------------------------
        // Classification
        // -------------------------------------------------------------

        public static RepoPathKind ClassifyRepoPath(
            string repoPath,
            SvnPathSettings s,
            out string rootName)
        {
            return ClassifyRepoPath(
                repoPath, s, out rootName, out _);
        }

        public static RepoPathKind ClassifyRepoPath(
            string repoPath,
            SvnPathSettings s,
            out string rootName,
            out string rootRepoPath)
        {
            rootName = null;
            rootRepoPath = null;

            if (s == null)
                return RepoPathKind.OutsideLayout;

            string raw = (repoPath ?? string.Empty).Trim().Trim('/');

            if (raw.Length == 0)
                return RepoPathKind.Container;

            if (!TryNormalizeRepoPath(raw, out string p, out _))
                return RepoPathKind.OutsideLayout;

            ParsePatterns(
                s, out List<LayoutPattern> patterns, out _);

            if (IsContainerPath(p, s, patterns))
                return RepoPathKind.Container;

            if (string.Equals(
                    p, s.TrunkRepoPath, StringComparison.Ordinal))
            {
                rootName = LastSegment(p);
                rootRepoPath = p;
                return RepoPathKind.Trunk;
            }

            LayoutPattern rootMatch = BestPatternMatch(p, patterns);

            if (rootMatch != null)
            {
                if (HasAmbiguousOppositeMatch(p, patterns, rootMatch))
                    return RepoPathKind.OutsideLayout;

                rootName = DisplayNameForRoot(p, rootMatch.Kind, s);
                rootRepoPath = p;
                return rootMatch.Kind;
            }

            // Subfolder: longest proper prefix that is itself a root.
            string[] segments = p.Split('/');

            for (int length = segments.Length - 1; length >= 1; length--)
            {
                string prefix = string.Join(
                    "/", segments.Take(length));

                if (string.Equals(
                        prefix,
                        s.TrunkRepoPath,
                        StringComparison.Ordinal))
                {
                    rootName = LastSegment(prefix);
                    rootRepoPath = prefix;
                    return RepoPathKind.TrunkSubfolder;
                }

                if (IsContainerPath(prefix, s, patterns))
                    continue;

                LayoutPattern prefixMatch =
                    BestPatternMatch(prefix, patterns);

                if (prefixMatch == null)
                    continue;

                if (HasAmbiguousOppositeMatch(
                        prefix, patterns, prefixMatch))
                {
                    continue;
                }

                rootName = DisplayNameForRoot(
                    prefix, prefixMatch.Kind, s);
                rootRepoPath = prefix;

                return prefixMatch.Kind == RepoPathKind.Branch
                    ? RepoPathKind.BranchSubfolder
                    : RepoPathKind.TagSubfolder;
            }

            return RepoPathKind.OutsideLayout;
        }

        public static bool IsContainerRepoPath(
            string repoPath,
            SvnPathSettings s)
        {
            return ClassifyRepoPath(repoPath, s, out _) ==
                   RepoPathKind.Container;
        }

        public static bool IsBranchOrTagRoot(
            string repoPath,
            SvnPathSettings s)
        {
            RepoPathKind kind =
                ClassifyRepoPath(repoPath, s, out _);

            return kind == RepoPathKind.Branch ||
                   kind == RepoPathKind.Tag;
        }

        public static bool IsOperationRoot(
            string repoPath,
            SvnPathSettings s)
        {
            RepoPathKind kind =
                ClassifyRepoPath(repoPath, s, out _);

            return kind == RepoPathKind.Trunk ||
                   kind == RepoPathKind.Branch ||
                   kind == RepoPathKind.Tag;
        }

        public static bool IsMergeSourceRoot(
            string repoPath,
            SvnPathSettings s)
        {
            // An explicitly configured MergeSourcePath is the one
            // deliberate exception: it may live outside the layout,
            // but only as a merge source, never as the WC anchor.
            return IsOperationRoot(repoPath, s) ||
                   IsConfiguredMergeSourcePath(repoPath, s);
        }

        public static bool IsConfiguredMergeSourcePath(
            string repoPath,
            SvnPathSettings s)
        {
            if (s == null ||
                string.IsNullOrWhiteSpace(s.MergeSourcePath))
            {
                return false;
            }

            if (!TryNormalizeRepoPath(
                    repoPath, out string p, out _))
            {
                return false;
            }

            string configuredRaw = s.MergeSourcePath.Trim();

            if (configuredRaw.StartsWith(
                    "^/", StringComparison.Ordinal))
            {
                configuredRaw = configuredRaw.Substring(2);
            }

            if (!TryNormalizeRepoPath(
                    configuredRaw,
                    out string configured,
                    out _))
            {
                return false;
            }

            return string.Equals(
                       p, configured, StringComparison.Ordinal) ||
                   string.Equals(
                       p,
                       ResolveSourceRepoPath(configured, s),
                       StringComparison.Ordinal);
        }

        public static string DescribeOperationRootProblem(
            string repoPath,
            SvnPathSettings s)
        {
            if (s == null)
                return "Path settings are missing.";

            string raw = (repoPath ?? string.Empty).Trim().Trim('/');

            if (raw.Length == 0)
            {
                return
                    "The repository root is a container, not a " +
                    $"trunk/branch/tag root ({DescribeLayout(s)}).";
            }

            if (!TryNormalizeRepoPath(raw, out string p, out string err))
                return $"Invalid repository path '{raw}': {err}";

            RepoPathKind kind =
                ClassifyRepoPath(p, s, out string rootName);

            string problem;

            switch (kind)
            {
                case RepoPathKind.Trunk:
                case RepoPathKind.Branch:
                case RepoPathKind.Tag:
                    problem = $"'{p}' is a valid operation root.";
                    break;

                case RepoPathKind.Container:
                    problem =
                        $"'{p}' is a container, not a trunk/branch/tag " +
                        $"root ({DescribeLayout(s)}).";
                    break;

                case RepoPathKind.TrunkSubfolder:
                    problem =
                        $"'{p}' is a subfolder of trunk " +
                        $"('{s.TrunkRepoPath}'), not a trunk root.";
                    break;

                case RepoPathKind.BranchSubfolder:
                    problem =
                        $"'{p}' is a subfolder of branch '{rootName}', " +
                        "not a branch root. If the parent folder is " +
                        "really a container for nested branches, add " +
                        $"'{ParentPatternHint(p, s)}' to Additional " +
                        "branch patterns in Path Settings.";
                    break;

                case RepoPathKind.TagSubfolder:
                    problem =
                        $"'{p}' is a subfolder of tag '{rootName}', " +
                        "not a tag root. If the parent folder is " +
                        "really a container for nested tags, add " +
                        $"'{ParentPatternHint(p, s)}' to Additional " +
                        "tag patterns in Path Settings.";
                    break;

                default:
                    problem =
                        $"'{p}' is outside the configured layout " +
                        $"({DescribeLayout(s)}). Add " +
                        $"'{ParentPatternHint(p, s)}' or the exact " +
                        $"'{StripLayoutRoot(p, s)}' to Additional " +
                        "branch/tag patterns in Path Settings if this " +
                        "path really is a branch/tag root.";
                    break;
            }

            if (!TryValidateLayoutPatterns(s, out string layoutError))
            {
                problem +=
                    " Layout pattern configuration is invalid: " +
                    layoutError;
            }

            return problem;
        }

        // -------------------------------------------------------------
        // Input resolution (dropdown value / typed name / path / URL)
        // -------------------------------------------------------------

        public static string ResolveSourceRepoPath(
            string input,
            SvnPathSettings s)
        {
            if (s == null)
                throw new ArgumentNullException(nameof(s));

            if (!TryNormalizeRepoPath(
                    input,
                    out string path,
                    out string error))
            {
                throw new SvnPathException(error);
            }

            string layout = s.LayoutRootNorm;

            if (layout.Length == 0)
                return path;

            bool alreadyRooted =
                path.Equals(layout, StringComparison.Ordinal) ||
                path.StartsWith(
                    layout + "/",
                    StringComparison.Ordinal);

            return alreadyRooted ? path : $"{layout}/{path}";
        }

        /// <summary>
        /// Candidates for a merge source. The caller checks which
        /// candidates exist in the repository; more than one existing
        /// candidate is reported as ambiguous there.
        /// </summary>
        public static List<string> GetBareNameCandidates(
            string name,
            SvnPathSettings s)
        {
            return GetInputCandidates(name, s, null);
        }

        /// <summary>
        /// Candidates for a switch target. isTag=true accepts tags
        /// only; isTag=false accepts trunk, branches and tags, which
        /// preserves the existing Branch panel behaviour.
        /// </summary>
        public static List<string> GetSwitchCandidates(
            string name,
            SvnPathSettings s,
            bool isTag)
        {
            return GetInputCandidates(name, s, isTag);
        }

        private static List<string> GetInputCandidates(
            string input,
            SvnPathSettings s,
            bool? isTag)
        {
            if (s == null)
                throw new ArgumentNullException(nameof(s));

            if (!TryNormalizeInput(input, s, out string p, out string err))
                throw new SvnPathException(err);

            var candidates = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            void AddCandidate(string repoPath)
            {
                if (string.IsNullOrEmpty(repoPath) ||
                    !seen.Add(repoPath))
                {
                    return;
                }

                RepoPathKind kind =
                    ClassifyRepoPath(repoPath, s, out _);

                bool accepted;

                if (isTag == true)
                {
                    accepted = kind == RepoPathKind.Tag;
                }
                else if (isTag == false)
                {
                    accepted =
                        kind == RepoPathKind.Trunk ||
                        kind == RepoPathKind.Branch ||
                        kind == RepoPathKind.Tag;
                }
                else
                {
                    accepted =
                        kind == RepoPathKind.Trunk ||
                        kind == RepoPathKind.Branch ||
                        kind == RepoPathKind.Tag ||
                        IsConfiguredMergeSourcePath(repoPath, s);
                }

                if (accepted)
                    candidates.Add(repoPath);
                else
                    seen.Remove(repoPath);
            }

            // Explicit repo-relative path, with or without LayoutRoot.
            string explicitPath = ResolveSourceRepoPath(p, s);
            AddCandidate(explicitPath);
            AddCandidate(p);

            // "trunk" is an explicit trunk reference, not a bare branch
            // name: do not also probe branches/trunk and tags/trunk.
            // A branch/tag literally named like the trunk folder must be
            // entered as a full path, e.g. "branches/trunk".
            bool isTrunkInput =
                isTag != true &&
                (string.Equals(explicitPath, s.TrunkRepoPath, StringComparison.Ordinal) ||
                 string.Equals(p, s.TrunkPath, StringComparison.Ordinal));

            bool isExplicitContainerPath =
                explicitPath.StartsWith(s.BranchesRepoPath + "/", StringComparison.Ordinal) ||
                explicitPath.StartsWith(s.TagsRepoPath + "/", StringComparison.Ordinal);

            if (!isTrunkInput && !isExplicitContainerPath)
            {
                // Display name relative to the default containers:
                // "New" and, for nested branches, "feature/New".
                AddCandidate(Join(s.BranchesRepoPath, p));
                AddCandidate(Join(s.TagsRepoPath, p));
            }

            // Bare name under a single-wildcard pattern:
            // "123" also checks "hotfixes/123" when configured.
            if (!isTrunkInput && !p.Contains("/"))
            {
                ParsePatterns(
                    s, out List<LayoutPattern> patterns, out _);

                foreach (LayoutPattern pattern in patterns)
                {
                    if (pattern.WildcardCount != 1)
                        continue;

                    string candidate = string.Join(
                        "/",
                        pattern.Segments.Select(
                            segment => segment == "*" ? p : segment));

                    AddCandidate(candidate);
                }
            }

            if (candidates.Count > 0)
                return candidates;

            // No candidate: explain using the most specific path the
            // user probably meant, so the hint names the pattern to add.
            string diagnostic = ResolveSourceRepoPath(p, s);

            foreach (string probe in new[]
                     {
                         Join(s.BranchesRepoPath, p),
                         Join(s.TagsRepoPath, p)
                     })
            {
                RepoPathKind probeKind =
                    ClassifyRepoPath(probe, s, out _);

                if (probeKind == RepoPathKind.BranchSubfolder ||
                    probeKind == RepoPathKind.TagSubfolder)
                {
                    diagnostic = probe;
                    break;
                }
            }

            string kindHint = isTag == true
                ? "tag"
                : isTag == false
                    ? "branch/tag"
                    : "merge source";

            throw new SvnPathException(
                $"'{input?.Trim()}' is not a {kindHint} root. " +
                DescribeOperationRootProblem(diagnostic, s));
        }

        private static bool TryNormalizeInput(
            string input,
            SvnPathSettings s,
            out string path,
            out string error)
        {
            path = null;
            error = null;

            string p = (input ?? string.Empty)
                .Trim()
                .Replace('\\', '/');

            if (p.Length == 0)
            {
                error = "Path is empty.";
                return false;
            }

            if (SchemeRx.IsMatch(p))
            {
                string repoRoot = TrimUrl(s.RepoRootUrl);

                if (repoRoot.Length == 0 ||
                    !p.StartsWith(
                        repoRoot + "/",
                        StringComparison.Ordinal))
                {
                    error =
                        "URL is not under the configured repository " +
                        "root. Provide a repo-relative path (e.g. " +
                        "'branches/New') or a URL inside this " +
                        "repository.";
                    return false;
                }

                p = p.Substring(repoRoot.Length + 1);

                p = string.Join(
                    "/",
                    p.Split(
                            new[] { '/' },
                            StringSplitOptions.RemoveEmptyEntries)
                        .Select(Uri.UnescapeDataString));
            }
            else if (p.StartsWith("^/", StringComparison.Ordinal))
            {
                p = p.Substring(2);
            }
            else if (p.StartsWith("^", StringComparison.Ordinal))
            {
                p = p.Substring(1);
            }

            p = p.Trim('/');

            return TryNormalizeRepoPath(p, out path, out error);
        }

        // -------------------------------------------------------------
        // Pattern parsing / matching
        // -------------------------------------------------------------

        private static void ParsePatterns(
            SvnPathSettings s,
            out List<LayoutPattern> patterns,
            out string error)
        {
            patterns = new List<LayoutPattern>();
            var errors = new List<string>();

            AddPattern(
                patterns,
                errors,
                Join(s.BranchesRepoPath, "*"),
                RepoPathKind.Branch,
                s,
                isDefault: true);

            AddPattern(
                patterns,
                errors,
                Join(s.TagsRepoPath, "*"),
                RepoPathKind.Tag,
                s,
                isDefault: true);

            foreach (string raw in SplitPatternList(
                         s.AdditionalBranchPatterns))
            {
                AddPattern(
                    patterns,
                    errors,
                    raw,
                    RepoPathKind.Branch,
                    s,
                    isDefault: false);
            }

            foreach (string raw in SplitPatternList(
                         s.AdditionalTagPatterns))
            {
                AddPattern(
                    patterns,
                    errors,
                    raw,
                    RepoPathKind.Tag,
                    s,
                    isDefault: false);
            }

            ValidatePatternConflicts(patterns, errors);

            error = errors.Count == 0
                ? null
                : string.Join(" ", errors);
        }

        private static IEnumerable<string> SplitPatternList(
            string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                yield break;

            foreach (string part in value.Split(
                         new[] { ';', '\n', '\r' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();

                if (trimmed.Length > 0)
                    yield return trimmed;
            }
        }

        private static void AddPattern(
            List<LayoutPattern> patterns,
            List<string> errors,
            string raw,
            RepoPathKind kind,
            SvnPathSettings s,
            bool isDefault)
        {
            if (!TryNormalizePattern(
                    raw, s, isDefault,
                    out string repoPattern,
                    out string error))
            {
                errors.Add(error);
                return;
            }

            if (patterns.Any(p =>
                    p.Kind == kind &&
                    string.Equals(
                        p.RepoPattern,
                        repoPattern,
                        StringComparison.Ordinal)))
            {
                return;
            }

            string[] segments = repoPattern.Split('/');

            patterns.Add(new LayoutPattern
            {
                Kind = kind,
                RepoPattern = repoPattern,
                Segments = segments,
                LiteralCount =
                    segments.Count(segment => segment != "*"),
                WildcardCount =
                    segments.Count(segment => segment == "*")
            });
        }

        private static bool TryNormalizePattern(
            string raw,
            SvnPathSettings s,
            bool isDefault,
            out string repoPattern,
            out string error)
        {
            repoPattern = null;
            error = null;

            string p = (raw ?? string.Empty)
                .Trim()
                .Replace('\\', '/');

            if (p.StartsWith("^/", StringComparison.Ordinal))
                p = p.Substring(2);
            else if (p.StartsWith("^", StringComparison.Ordinal))
                p = p.Substring(1);

            p = p.Trim('/');

            if (p.Length == 0)
            {
                error = "Layout pattern is empty.";
                return false;
            }

            if (SchemeRx.IsMatch(p))
            {
                error =
                    $"Layout pattern '{raw}' must be repo-relative, " +
                    "not a URL.";
                return false;
            }

            if (!isDefault)
            {
                string layout = s.LayoutRootNorm;

                bool alreadyRooted =
                    layout.Length > 0 &&
                    (p.Equals(layout, StringComparison.Ordinal) ||
                     p.StartsWith(
                         layout + "/",
                         StringComparison.Ordinal));

                if (layout.Length > 0 && !alreadyRooted)
                    p = layout + "/" + p;
            }

            string[] segments = p.Split(
                new[] { '/' },
                StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0 ||
                segments.Length > MaxPatternSegments)
            {
                error =
                    $"Layout pattern '{raw}' must have between 1 and " +
                    $"{MaxPatternSegments} segments.";
                return false;
            }

            if (segments[0] == "*")
            {
                error =
                    $"Layout pattern '{raw}' must start with a literal " +
                    "folder name; '*' is only allowed in later " +
                    "segments.";
                return false;
            }

            int wildcards = 0;

            foreach (string segment in segments)
            {
                if (segment == "*")
                {
                    wildcards++;
                    continue;
                }

                if (segment.IndexOf('*') >= 0)
                {
                    error =
                        $"Layout pattern '{raw}' uses a partial " +
                        "wildcard. '*' must be a whole segment " +
                        "(for example 'branches/feature/*').";
                    return false;
                }

                if (segment == "." ||
                    segment == ".." ||
                    segment != segment.Trim() ||
                    segment.Any(c =>
                        c == '"' ||
                        c == '\'' ||
                        c == '@' ||
                        c == ':' ||
                        char.IsControl(c)))
                {
                    error =
                        $"Layout pattern '{raw}' contains an invalid " +
                        $"segment '{segment}'.";
                    return false;
                }
            }

            if (wildcards > MaxPatternWildcards)
            {
                error =
                    $"Layout pattern '{raw}' has too many '*' " +
                    "segments.";
                return false;
            }

            repoPattern = string.Join("/", segments);

            if (string.Equals(
                    repoPattern,
                    s.LayoutRootNorm,
                    StringComparison.Ordinal) ||
                string.Equals(
                    repoPattern,
                    s.BranchesRepoPath,
                    StringComparison.Ordinal) ||
                string.Equals(
                    repoPattern,
                    s.TagsRepoPath,
                    StringComparison.Ordinal))
            {
                error =
                    $"Layout pattern '{raw}' is a container, not a " +
                    "branch/tag root pattern.";
                return false;
            }

            if (PatternMatchesPath(repoPattern, s.TrunkRepoPath) ||
                PatternIsAncestorOf(repoPattern, s.TrunkRepoPath) ||
                PatternCanMatchDescendantOf(
                    repoPattern, s.TrunkRepoPath))
            {
                error =
                    $"Layout pattern '{raw}' overlaps trunk " +
                    $"('{s.TrunkRepoPath}').";
                return false;
            }

            if (PatternIsAncestorOf(
                    repoPattern, s.BranchesRepoPath) ||
                PatternIsAncestorOf(
                    repoPattern, s.TagsRepoPath))
            {
                error =
                    $"Layout pattern '{raw}' would turn a layout " +
                    "container into a branch/tag root.";
                return false;
            }

            return true;
        }

        private static void ValidatePatternConflicts(
            List<LayoutPattern> patterns,
            List<string> errors)
        {
            for (int i = 0; i < patterns.Count; i++)
            {
                for (int j = i + 1; j < patterns.Count; j++)
                {
                    LayoutPattern a = patterns[i];
                    LayoutPattern b = patterns[j];

                    if (a.Kind == b.Kind)
                        continue;

                    if (a.Segments.Length != b.Segments.Length)
                        continue;

                    if (a.LiteralCount != b.LiteralCount)
                        continue;

                    if (!PatternsCompatible(a, b))
                        continue;

                    errors.Add(
                        $"Branch pattern '{a.RepoPattern}' and tag " +
                        $"pattern '{b.RepoPattern}' can match the " +
                        "same path; make one of them more specific.");
                }
            }
        }

        private static bool PatternsCompatible(
            LayoutPattern a,
            LayoutPattern b)
        {
            for (int i = 0; i < a.Segments.Length; i++)
            {
                if (a.Segments[i] != "*" &&
                    b.Segments[i] != "*" &&
                    !string.Equals(
                        a.Segments[i],
                        b.Segments[i],
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static LayoutPattern BestPatternMatch(
            string path,
            List<LayoutPattern> patterns)
        {
            LayoutPattern best = null;

            foreach (LayoutPattern pattern in patterns)
            {
                if (!PatternMatchesPath(pattern.RepoPattern, path))
                    continue;

                if (best == null ||
                    pattern.Segments.Length > best.Segments.Length ||
                    (pattern.Segments.Length == best.Segments.Length &&
                     pattern.LiteralCount > best.LiteralCount))
                {
                    best = pattern;
                }
            }

            return best;
        }

        private static bool HasAmbiguousOppositeMatch(
            string path,
            List<LayoutPattern> patterns,
            LayoutPattern best)
        {
            return patterns.Any(pattern =>
                pattern.Kind != best.Kind &&
                pattern.Segments.Length == best.Segments.Length &&
                pattern.LiteralCount == best.LiteralCount &&
                PatternMatchesPath(pattern.RepoPattern, path));
        }

        private static bool PatternMatchesPath(
            string pattern,
            string path)
        {
            if (string.IsNullOrEmpty(pattern) ||
                string.IsNullOrEmpty(path))
            {
                return false;
            }

            string[] patternSegments = pattern.Split('/');
            string[] pathSegments = path.Split('/');

            if (patternSegments.Length != pathSegments.Length)
                return false;

            for (int i = 0; i < patternSegments.Length; i++)
            {
                if (patternSegments[i] != "*" &&
                    !string.Equals(
                        patternSegments[i],
                        pathSegments[i],
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool PatternIsAncestorOf(
            string pattern,
            string path)
        {
            if (string.IsNullOrEmpty(pattern) ||
                string.IsNullOrEmpty(path))
            {
                return false;
            }

            string[] patternSegments = pattern.Split('/');
            string[] pathSegments = path.Split('/');

            if (patternSegments.Length >= pathSegments.Length)
                return false;

            for (int i = 0; i < patternSegments.Length; i++)
            {
                if (patternSegments[i] != "*" &&
                    !string.Equals(
                        patternSegments[i],
                        pathSegments[i],
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool PatternCanMatchDescendantOf(
            string pattern,
            string ancestorPath)
        {
            if (string.IsNullOrEmpty(pattern) ||
                string.IsNullOrEmpty(ancestorPath))
            {
                return false;
            }

            string[] patternSegments = pattern.Split('/');
            string[] ancestorSegments = ancestorPath.Split('/');

            if (patternSegments.Length <= ancestorSegments.Length)
                return false;

            for (int i = 0; i < ancestorSegments.Length; i++)
            {
                if (patternSegments[i] != "*" &&
                    !string.Equals(
                        patternSegments[i],
                        ancestorSegments[i],
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsContainerPath(
            string path,
            SvnPathSettings s,
            List<LayoutPattern> patterns)
        {
            if (path.Length == 0 ||
                string.Equals(
                    path, s.LayoutRootNorm, StringComparison.Ordinal) ||
                string.Equals(
                    path, s.BranchesRepoPath, StringComparison.Ordinal) ||
                string.Equals(
                    path, s.TagsRepoPath, StringComparison.Ordinal))
            {
                return true;
            }

            if (IsDescendant(s.TrunkRepoPath, path) ||
                IsDescendant(s.BranchesRepoPath, path) ||
                IsDescendant(s.TagsRepoPath, path))
            {
                return true;
            }

            string[] pathSegments = path.Split('/');

            foreach (LayoutPattern pattern in patterns)
            {
                if (pathSegments.Length >= pattern.Segments.Length)
                    continue;

                bool prefixMatches = true;

                for (int i = 0; i < pathSegments.Length; i++)
                {
                    if (pattern.Segments[i] != "*" &&
                        !string.Equals(
                            pattern.Segments[i],
                            pathSegments[i],
                            StringComparison.Ordinal))
                    {
                        prefixMatches = false;
                        break;
                    }
                }

                if (prefixMatches)
                    return true;
            }

            return false;
        }

        private static string DisplayNameForRoot(
            string repoPath,
            RepoPathKind kind,
            SvnPathSettings s)
        {
            if (kind == RepoPathKind.Branch &&
                IsDescendant(repoPath, s.BranchesRepoPath))
            {
                return repoPath.Substring(
                    s.BranchesRepoPath.Length + 1);
            }

            if (kind == RepoPathKind.Tag &&
                IsDescendant(repoPath, s.TagsRepoPath))
            {
                return repoPath.Substring(
                    s.TagsRepoPath.Length + 1);
            }

            return StripLayoutRoot(repoPath, s);
        }

        private static string ParentPatternHint(
            string repoPath,
            SvnPathSettings s)
        {
            int slash = repoPath.LastIndexOf('/');

            string parent = slash > 0
                ? repoPath.Substring(0, slash)
                : string.Empty;

            string hint = parent.Length == 0
                ? repoPath
                : parent + "/*";

            return StripLayoutRoot(hint, s);
        }

        private static string StripLayoutRoot(
            string repoPath,
            SvnPathSettings s)
        {
            string layout = s.LayoutRootNorm;
            string path = (repoPath ?? string.Empty).Trim('/');

            if (layout.Length > 0 &&
                path.StartsWith(
                    layout + "/",
                    StringComparison.Ordinal))
            {
                return path.Substring(layout.Length + 1);
            }

            return path;
        }

        private static bool IsDescendant(
            string path,
            string ancestor)
        {
            return !string.IsNullOrEmpty(path) &&
                   !string.IsNullOrEmpty(ancestor) &&
                   path.StartsWith(
                       ancestor + "/",
                       StringComparison.Ordinal);
        }

        private static string LastSegment(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            int slash = path.LastIndexOf('/');
            return slash >= 0
                ? path.Substring(slash + 1)
                : path;
        }

        private static string TrimUrl(string url)
        {
            string result = (url ?? string.Empty).Trim();

            while (result.EndsWith("/", StringComparison.Ordinal) &&
                   !result.EndsWith("://", StringComparison.Ordinal))
            {
                result = result.Substring(0, result.Length - 1);
            }

            return result;
        }

        private static string Join(string a, string b)
        {
            if (string.IsNullOrEmpty(a))
                return b;

            if (string.IsNullOrEmpty(b))
                return a;

            return $"{a}/{b}";
        }
    }
}
