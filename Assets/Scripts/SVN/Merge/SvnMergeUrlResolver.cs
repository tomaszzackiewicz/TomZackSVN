using System;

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
                    c == '`' || c == '(' || c == ')')
                {
                    return false;
                }
            }

            string[] segments = input.Split('/');

            foreach (string segment in segments)
            {
                if (string.IsNullOrWhiteSpace(segment) ||
                    segment == "." ||
                    segment == "..")
                {
                    return false;
                }
            }

            return true;
        }

        public static string ResolveSourceUrl(string input, string repoRoot)
        {
            if (string.IsNullOrWhiteSpace(input))
                throw new ArgumentException(
                    "Invalid SVN source path.",
                    nameof(input));

            if (string.IsNullOrWhiteSpace(repoRoot))
                throw new ArgumentException(
                    "Repository root is required.",
                    nameof(repoRoot));

            string path = input.Trim().Trim('/');

            if (!ValidateSourceInput(path))
                throw new ArgumentException(
                    "Invalid SVN source path.",
                    nameof(input));

            string root = repoRoot.Trim().TrimEnd('/');

            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException(
                    "Repository root is required.",
                    nameof(repoRoot));

            string relativePath;

            if (path.StartsWith("branches/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("tags/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("trunk/", StringComparison.OrdinalIgnoreCase) ||
                path.Equals("trunk", StringComparison.OrdinalIgnoreCase))
            {
                relativePath = path;
            }
            else
            {
                relativePath = $"branches/{path}";
            }

            string[] segments = relativePath.Split('/');

            for (int i = 0; i < segments.Length; i++)
                segments[i] = Uri.EscapeDataString(segments[i]);

            return $"{root}/{string.Join("/", segments)}";
        }

        public static string EscapeSvnArg(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg))
                return string.Empty;

            string cleaned = arg.Replace("\0", string.Empty).Trim();
            if (cleaned.Length == 0)
                return string.Empty;

            string escaped = cleaned.Replace("\"", "\\\"");
            if (escaped.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }) >= 0 || escaped.Contains('"'))
                return "\"" + escaped + "\"";

            return escaped;
        }
    }
}