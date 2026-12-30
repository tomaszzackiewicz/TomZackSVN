using System;
using System.Linq;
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
                    .Select(Uri.EscapeDataString));

            return $"{root}/{escapedPath}";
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