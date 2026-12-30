using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SVN.Core
{
    public sealed class SvnWcInfo
    {
        public string Url, RelativeUrl, RepoRoot, Uuid, WcRootAbsPath;
        public long Revision;

        public static async Task<SvnWcInfo> ReadAsync(string dir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(dir))
                throw new SvnPathException("Working-copy directory is empty.");

            ct.ThrowIfCancellationRequested();

            string xml = await SvnRunner.RunAsync(
                    "info --xml --non-interactive", dir, false, ct)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(xml))
                throw new SvnPathException("Empty output from 'svn info'.");

            XmlDocument doc;
            try
            {
                doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(xml);
            }
            catch (XmlException ex)
            {
                throw new SvnPathException(
                    $"Invalid XML from 'svn info': {ex.Message}");
            }

            XmlNode e = doc.SelectSingleNode("info/entry")
                        ?? throw new SvnPathException(
                            "Failed to read 'svn info'.");

            long.TryParse(
                e.Attributes?["revision"]?.Value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long rev);

            var info = new SvnWcInfo
            {
                Url = e.SelectSingleNode("url")?.InnerText?.Trim(),
                RelativeUrl = e.SelectSingleNode("relative-url")?.InnerText?.Trim(),
                RepoRoot = e.SelectSingleNode("repository/root")?.InnerText?.Trim(),
                Uuid = e.SelectSingleNode("repository/uuid")?.InnerText?.Trim(),
                WcRootAbsPath = e.SelectSingleNode("wc-info/wcroot-abspath")?.InnerText?.Trim(),
                Revision = rev
            };

            if (string.IsNullOrWhiteSpace(info.Url) ||
                string.IsNullOrWhiteSpace(info.RepoRoot))
            {
                throw new SvnPathException(
                    "'svn info' did not return URL/repository root.");
            }

            return info;
        }

        public string RepoPath
        {
            get
            {
                string p = (RelativeUrl ?? string.Empty).Trim();

                if (p.StartsWith("^", StringComparison.Ordinal))
                    p = p.Substring(1);

                p = p.Trim('/');

                if (p.Length == 0)
                    return string.Empty;

                return string.Join(
                    "/",
                    p.Split('/').Select(Uri.UnescapeDataString));
            }
        }

        public string BranchLabel(SvnPathSettings s)
        {
            string p = RepoPath;

            if (p.Length == 0)
                return "REPO-ROOT";

            if (s == null)
                return p.Replace('/', '_');

            if (p == s.TrunkRepoPath)
                return "trunk";

            if (p.StartsWith(
                    s.BranchesRepoPath + "/",
                    StringComparison.Ordinal))
            {
                return p.Substring(s.BranchesRepoPath.Length + 1);
            }

            if (p.StartsWith(
                    s.TagsRepoPath + "/",
                    StringComparison.Ordinal))
            {
                return "tag-" + p.Substring(s.TagsRepoPath.Length + 1);
            }

            return p.Replace('/', '_');
        }

        public bool IsContainerCheckout(SvnPathSettings s)
        {
            string p = RepoPath;

            if (p.Length == 0)
                return true;

            if (s == null)
                return false;

            return p == s.LayoutRootNorm
                || p == s.BranchesRepoPath
                || p == s.TagsRepoPath
                || IsAncestor(p, s.TrunkRepoPath)
                || IsAncestor(p, s.BranchesRepoPath)
                || IsAncestor(p, s.TagsRepoPath);
        }

        private static bool IsAncestor(string ancestor, string path)
        {
            return !string.IsNullOrEmpty(ancestor)
                && !string.IsNullOrEmpty(path)
                && path.StartsWith(
                    ancestor + "/",
                    StringComparison.Ordinal);
        }
    }
}