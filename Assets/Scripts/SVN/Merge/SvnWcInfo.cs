using System;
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
            string xml = await SvnRunner.RunAsync("info --xml --non-interactive", dir, false, ct)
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
                throw new SvnPathException($"Invalid XML from 'svn info': {ex.Message}");
            }

            XmlNode e = doc.SelectSingleNode("info/entry")
                        ?? throw new SvnPathException("Failed to read 'svn info'.");

            long.TryParse(e.Attributes?["revision"]?.Value, out long rev);

            return new SvnWcInfo
            {
                Url = e.SelectSingleNode("url")?.InnerText?.Trim(),
                RelativeUrl = e.SelectSingleNode("relative-url")?.InnerText?.Trim(),
                RepoRoot = e.SelectSingleNode("repository/root")?.InnerText?.Trim(),
                Uuid = e.SelectSingleNode("repository/uuid")?.InnerText?.Trim(),
                WcRootAbsPath = e.SelectSingleNode("wc-info/wcroot-abspath")?.InnerText?.Trim(),
                Revision = rev
            };
        }

        public string RepoPath => (RelativeUrl ?? "").TrimStart('^').Trim('/');

        public string BranchLabel(SvnPathSettings s)
        {
            string p = RepoPath;
            if (p.Length == 0) return "REPO-ROOT";
            if (p == s.TrunkRepoPath) return "trunk";
            if (p.StartsWith(s.BranchesRepoPath + "/", StringComparison.Ordinal))
                return p.Substring(s.BranchesRepoPath.Length + 1);
            if (p.StartsWith(s.TagsRepoPath + "/", StringComparison.Ordinal))
                return "tag-" + p.Substring(s.TagsRepoPath.Length + 1);
            return p.Replace('/', '_');
        }

        public bool IsContainerCheckout(SvnPathSettings s)
        {
            string p = RepoPath;
            return p.Length == 0
                || p == s.LayoutRootNorm
                || p == s.BranchesRepoPath
                || p == s.TagsRepoPath;
        }
    }
}