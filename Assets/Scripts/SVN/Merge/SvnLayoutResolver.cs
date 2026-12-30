using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SVN.Core
{
    public static class SvnLayoutResolver
    {
        static readonly Regex SchemeRx = new Regex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*://", RegexOptions.Compiled);

        public static bool TryNormalizeRepoPath(string raw, out string path, out string error)
        {
            path = null;
            error = null;
            string p = (raw ?? string.Empty).Trim().Replace('\\', '/');

            if (p.Length == 0)
            {
                error = "Path is empty.";
                return false;
            }

            if (SchemeRx.IsMatch(p) || p.StartsWith("^/", StringComparison.Ordinal))
            {
                error = "Provide a repo-relative path (e.g. 'branches/New'), not a full URL.";
                return false;
            }

            if (p.Any(c => c == '"' || c == '\'' || c == '@' || c == ':' || char.IsControl(c)))
            {
                error = "Path contains invalid characters (peg revision, quote or control character).";
                return false;
            }

            string[] segments = p.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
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
                throw new SvnPathException("RepoRootUrl is not set.");

            string root = repoRoot.Trim().TrimEnd('/');
            string path = (repoPath ?? "").Trim().Trim('/');

            if (path.Length == 0)
                return root;

            return root + "/" + string.Join(
                "/",
                path.Split('/')
                    .Where(s => s.Length > 0)
                    .Select(Uri.EscapeDataString));
        }

        public static string ResolveSourceRepoPath(string input, SvnPathSettings s)
        {
            if (!TryNormalizeRepoPath(input, out string path, out string error))
                throw new SvnPathException(error);

            string layout = s.LayoutRootNorm;
            if (layout.Length == 0) return path;

            bool alreadyRooted = path.Equals(layout, StringComparison.Ordinal) ||
                                 path.StartsWith(layout + "/", StringComparison.Ordinal);
            return alreadyRooted ? path : $"{layout}/{path}";
        }

        public static List<string> GetBareNameCandidates(string name, SvnPathSettings s)
        {
            if (!TryNormalizeRepoPath(name, out string p, out string err))
                throw new SvnPathException(err);

            if (p.Contains("/")) return new List<string> { ResolveSourceRepoPath(p, s) };

            if (p.Equals(s.TrunkPath, StringComparison.Ordinal))
                return new List<string> { s.TrunkRepoPath };

            return new List<string>
            {
                Join(s.BranchesRepoPath, p),
                Join(s.TagsRepoPath, p)
            };
        }

        static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : $"{a}/{b}";
    }
}