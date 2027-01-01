using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;

namespace SVN.Core
{
    public static class SvnMergeUrlResolver
    {
        public static bool ValidateSourceInput(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return false;

            input = input.Trim();

            if (input.Contains("://") ||
                input.StartsWith("/", StringComparison.Ordinal) ||
                input.StartsWith("^/", StringComparison.Ordinal) ||
                input.Contains("\\") ||
                input.Contains("\0"))
            {
                return false;
            }

            foreach (char c in input)
            {
                if (char.IsControl(c) ||
                    c == ';' || c == '|' || c == '&' ||
                    c == '>' || c == '<' || c == '$' ||
                    c == '`' || c == '(' || c == ')' ||
                    c == '"' || c == '\'' ||
                    c == '@' || c == ':')
                {
                    return false;
                }
            }

            string[] segments = input.Split('/');

            foreach (string segment in segments)
            {
                if (string.IsNullOrWhiteSpace(segment) ||
                    segment != segment.Trim() ||
                    segment == "." ||
                    segment == "..")
                {
                    return false;
                }
            }

            return true;
        }

        public static string ResolveSourceUrl(
            string input,
            string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                throw new ArgumentException(
                    "Invalid SVN source path.",
                    nameof(input));
            }

            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                throw new ArgumentException(
                    "Repository root is required.",
                    nameof(repoRoot));
            }

            string path = input.Trim().Trim('/');

            if (!ValidateSourceInput(path) ||
                path.Equals("branches", StringComparison.Ordinal) ||
                path.Equals("tags", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Invalid SVN source path.",
                    nameof(input));
            }

            string root = repoRoot.Trim().TrimEnd('/');

            if (root.Length == 0)
            {
                throw new ArgumentException(
                    "Repository root is required.",
                    nameof(repoRoot));
            }

            string relativePath;

            if (path.StartsWith(
                    "branches/",
                    StringComparison.Ordinal) ||
                path.StartsWith(
                    "tags/",
                    StringComparison.Ordinal) ||
                path.StartsWith(
                    "trunk/",
                    StringComparison.Ordinal) ||
                path.Equals("trunk", StringComparison.Ordinal))
            {
                relativePath = path;
            }
            else
            {
                relativePath = $"branches/{path}";
            }

            string escapedPath = string.Join(
                "/",
                relativePath
                    .Split('/')
                    .Select(segment => Uri.EscapeDataString(
                        Uri.UnescapeDataString(segment))));

            return $"{root}/{escapedPath}";
        }

        /// <summary>
        /// Layout-aware overload. The two-argument overload above is
        /// kept for compatibility and still assumes the classic
        /// trunk/branches/tags layout; new code should pass settings
        /// so additional branch/tag patterns resolve correctly.
        /// Existence is not checked here (merge context resolution
        /// does that); a bare name keeps the old branches/&lt;name&gt;
        /// preference when several pattern candidates are possible.
        /// </summary>
        public static string ResolveSourceUrl(
            string input,
            string repoRoot,
            SvnPathSettings paths)
        {
            if (paths == null)
                return ResolveSourceUrl(input, repoRoot);

            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                throw new ArgumentException(
                    "Repository root is required.",
                    nameof(repoRoot));
            }

            List<string> candidates = SvnLayoutResolver
                .GetBareNameCandidates(input, paths)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (candidates.Count == 0)
            {
                throw new ArgumentException(
                    "Invalid SVN source path.",
                    nameof(input));
            }

            string chosen = null;
            string trimmed = (input ?? string.Empty).Trim().Trim('/');

            if (candidates.Count == 1)
            {
                chosen = candidates[0];
            }
            else if (!trimmed.Contains("/"))
            {
                string preferred = paths.BranchesRepoPath + "/" + trimmed;

                if (candidates.Contains(preferred))
                    chosen = preferred;
            }

            if (chosen == null)
            {
                throw new SvnPathException(
                    $"Name '{input?.Trim()}' is ambiguous. " +
                    "Enter a full repo-relative path:\n" +
                    string.Join("\n", candidates.Select(c => "  " + c)));
            }

            return SvnLayoutResolver.BuildUrl(repoRoot, chosen);
        }

        public static string EscapeSvnArg(string arg)
        {
            if (arg == null)
                return "\"\"";

            string cleaned = arg.Replace("\0", string.Empty);

            if (cleaned.Length == 0)
                return "\"\"";

            bool needsQuotes = cleaned.Any(c =>
                c == ' ' ||
                c == '\t' ||
                c == '\r' ||
                c == '\n' ||
                c == '"');

            if (!needsQuotes)
                return cleaned;

            var result = new StringBuilder(cleaned.Length + 2);
            result.Append('"');

            int backslashes = 0;

            foreach (char c in cleaned)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    result.Append('\\', backslashes * 2 + 1);
                    result.Append('"');
                }
                else
                {
                    result.Append('\\', backslashes);
                    result.Append(c);
                }

                backslashes = 0;
            }

            result.Append('\\', backslashes * 2);
            result.Append('"');

            return result.ToString();
        }
    }
}
