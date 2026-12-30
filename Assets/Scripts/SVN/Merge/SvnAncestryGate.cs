using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SVN.Core
{
    public sealed class SvnAncestryReport
    {
        public bool Ok;
        public string SourceUrl, TargetUrl;
        public readonly List<string> Errors = new List<string>();
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Info = new List<string>();
        public readonly List<string> SourceLine = new List<string>();
        public readonly List<string> TargetLine = new List<string>();
    }

    public static class SvnAncestryGate
    {
        const int MaxHops = 12;

        public static async Task<SvnAncestryReport> ValidateAsync(
    string operationDir,
    SvnPathSettings s,
    string sourceRepoPath,
    CancellationToken ct)
        {
            var r = new SvnAncestryReport();
            ct.ThrowIfCancellationRequested();

            var wc = await SvnWcInfo.ReadAsync(operationDir, ct).ConfigureAwait(false);
            r.TargetUrl = wc.Url;
            r.SourceUrl = SvnLayoutResolver.BuildUrl(s.RepoRootUrl, sourceRepoPath);
            r.Info.Add($"WC: {wc.RelativeUrl} @ r{wc.Revision} (anchor: {operationDir})");

            string sourceUuid = await GetUuidAsync(r.SourceUrl, operationDir, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(wc.Uuid) || string.IsNullOrWhiteSpace(sourceUuid))
            {
                r.Warnings.Add("Could not verify repository UUID for source or working copy.");
            }
            else if (!string.Equals(wc.Uuid, sourceUuid, StringComparison.Ordinal))
            {
                r.Errors.Add("Repository UUID mismatch between source and working copy.");
            }

            if (wc.IsContainerCheckout(s))
            {
                r.Errors.Add(
                    $"Operation directory is still anchored at '{wc.RelativeUrl}' (root/container), not at a branch root.\n" +
                    $"Auto-anchor did not resolve a branch root. Check layout paths: trunk='{s.TrunkPath}', branches='{s.BranchesPath}', tags='{s.TagsPath}', " +
                    $"and that the local '{s.TrunkPath}' directory exists and is versioned.\n" +
                    "Switching or merging the container directory would cause E195012.");
                r.Ok = false;
                return r;
            }

            ct.ThrowIfCancellationRequested();
            r.SourceLine.AddRange(await GetHistoryLineAsync(r.SourceUrl, wc.RepoRoot, operationDir, ct).ConfigureAwait(false));
            r.TargetLine.AddRange(await GetHistoryLineAsync(r.TargetUrl, wc.RepoRoot, operationDir, ct).ConfigureAwait(false));

            var shared = r.SourceLine.Intersect(r.TargetLine, StringComparer.Ordinal).ToList();
            r.Info.Add("Source line: " + (r.SourceLine.Count > 0 ? string.Join(" -> ", r.SourceLine) : "(none)"));
            r.Info.Add("Target line: " + (r.TargetLine.Count > 0 ? string.Join(" -> ", r.TargetLine) : "(none)"));

            if (shared.Count == 0)
            {
                string hint = r.TargetLine.Count > 0
                    ? string.Join(", ", r.TargetLine)
                    : "a branch sharing history via 'svn copy'";
                r.Errors.Add(
                    "No common history line (this is NOT a directory hierarchy problem).\n" +
                    $"Set source to one of: {hint}.\n" +
                    "If the branch was created via 'svn add' instead of 'svn copy', recreate it via svn copy.");
            }
            else
            {
                r.Info.Add("Common ancestor: " + string.Join(", ", shared));
            }

            string eligible = await SvnRunner.RunAsync(
                $"mergeinfo {SvnMergeUrlResolver.EscapeSvnArg(r.SourceUrl)} . --show-revs eligible",
                operationDir, false, ct).ConfigureAwait(false);

            if (eligible != null && eligible.TrimStart().StartsWith("svn: E", StringComparison.OrdinalIgnoreCase))
                r.Errors.Add("mergeinfo --show-revs eligible failed: " + eligible.Trim());

            r.Ok = r.Errors.Count == 0;
            return r;
        }

        static async Task<string> GetUuidAsync(string url, string dir, CancellationToken ct)
        {
            string xml = await SvnRunner.RunAsync(
                $"info --xml --non-interactive {SvnMergeUrlResolver.EscapeSvnArg(url)}", dir, false, ct)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(xml))
                return null;

            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(xml);
                return doc.SelectSingleNode("info/entry/repository/uuid")?.InnerText?.Trim();
            }
            catch (XmlException)
            {
                return null;
            }
        }

        static async Task<List<string>> GetHistoryLineAsync(
            string url, string repoRoot, string dir, CancellationToken ct)
        {
            var line = new List<string>();
            string current = (url ?? string.Empty).TrimEnd('/');
            string normalizedRoot = (repoRoot ?? string.Empty).TrimEnd('/');
            long peg = 0;

            for (int hop = 0; hop < MaxHops; hop++)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(current))
                    break;

                string target = peg > 0 ? $"{current}@{peg}" : current;

                string xml = await SvnRunner.RunAsync(
                    $"log --stop-on-copy -v --xml -r 0:HEAD --limit 1 --non-interactive {SvnMergeUrlResolver.EscapeSvnArg(target)}",
                    dir, false, ct).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(xml))
                    break;

                XmlDocument doc = new XmlDocument { XmlResolver = null };
                try
                {
                    doc.LoadXml(xml);
                }
                catch (XmlException)
                {
                    break;
                }

                XmlNode entry = doc.SelectSingleNode("descendant::logentry");
                if (entry == null)
                    break;

                string repoPath;
                if (!string.IsNullOrEmpty(normalizedRoot) &&
                    current.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
                    current.Length >= normalizedRoot.Length)
                {
                    repoPath = "/" + current.Substring(normalizedRoot.Length).Trim('/');
                }
                else
                {
                    repoPath = current;
                }

                line.Add(repoPath);

                XmlNode copy = entry.SelectNodes("descendant::path")?
                    .Cast<XmlNode>()
                    .FirstOrDefault(n => n.Attributes?["copyfrom-path"] != null);

                string fromPath = copy?.Attributes?["copyfrom-path"]?.Value;
                string fromRev = copy?.Attributes?["copyfrom-rev"]?.Value;

                if (string.IsNullOrEmpty(fromPath) || !long.TryParse(fromRev, out peg) || peg <= 0)
                    break;

                current = string.IsNullOrEmpty(normalizedRoot)
                    ? fromPath
                    : normalizedRoot + "/" + fromPath.TrimStart('/');
            }

            return line;
        }
    }
}