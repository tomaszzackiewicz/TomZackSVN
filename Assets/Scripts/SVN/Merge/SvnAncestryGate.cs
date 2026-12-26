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

            var wc = await SvnWcInfo.ReadAsync(operationDir, ct).ConfigureAwait(false);
            r.TargetUrl = wc.Url;
            r.SourceUrl = SvnLayoutResolver.BuildUrl(s.RepoRootUrl, sourceRepoPath);
            r.Info.Add($"WC: {wc.RelativeUrl} @ r{wc.Revision} (anchor: {operationDir})");

            if (!string.Equals(wc.Uuid, await GetUuidAsync(r.SourceUrl, operationDir, ct), StringComparison.Ordinal))
                r.Errors.Add("Repository UUID mismatch between source and working copy.");

            if (wc.IsContainerCheckout(s))
            {
                r.Errors.Add(
                    $"Working copy is anchored at '{wc.RelativeUrl}' (root/container), not at a branch root.\n" +
                    $"Set 'WC anchor' to subdirectory '{s.TrunkPath}' or checkout ^/{s.TrunkRepoPath}.\n" +
                    "This is the cause of E195012 — switching from a trunk's parent directory does not share history with the branch.");
            }

            r.SourceLine.AddRange(await GetHistoryLineAsync(r.SourceUrl, wc.RepoRoot, operationDir, ct));
            r.TargetLine.AddRange(await GetHistoryLineAsync(r.TargetUrl, wc.RepoRoot, operationDir, ct));

            var shared = r.SourceLine.Intersect(r.TargetLine, StringComparer.Ordinal).ToList();
            r.Info.Add("Source line: " + string.Join(" -> ", r.SourceLine));
            r.Info.Add("Target line: " + string.Join(" -> ", r.TargetLine));

            if (shared.Count == 0)
            {
                r.Errors.Add(
                    "No common history line (this is NOT a directory hierarchy problem).\n" +
                    $"Set source to one of: {string.Join(", ", r.TargetLine)}.\n" +
                    "If the branch was created via 'svn add' instead of 'svn copy' — recreate it via svn copy.");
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

            var doc = new XmlDocument();
            doc.LoadXml(xml);
            return doc.SelectSingleNode("info/entry/repository/uuid")?.InnerText?.Trim();
        }

        static async Task<List<string>> GetHistoryLineAsync(
            string url, string repoRoot, string dir, CancellationToken ct)
        {
            var line = new List<string>();
            string current = url;
            long peg = 0;

            for (int hop = 0; hop < MaxHops; hop++)
            {
                string target = peg > 0 ? $"{current}@{peg}" : current;

                string xml = await SvnRunner.RunAsync(
                    $"log --stop-on-copy -v --xml -r 0:HEAD --limit 1 --non-interactive {SvnMergeUrlResolver.EscapeSvnArg(target)}",
                    dir, false, ct).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(xml)) break;

                var doc = new XmlDocument();
                doc.LoadXml(xml);
                XmlNode entry = doc.SelectSingleNode("descendant::logentry");
                if (entry == null) break;

                string repoPath = "/" + current.Substring(repoRoot.TrimEnd('/').Length).Trim('/');
                line.Add(repoPath);

                XmlNode copy = entry.SelectNodes("descendant::path")?
                    .Cast<XmlNode>()
                    .FirstOrDefault(n => n.Attributes?["copyfrom-path"] != null);

                string fromPath = copy?.Attributes?["copyfrom-path"]?.Value;
                string fromRev = copy?.Attributes?["copyfrom-rev"]?.Value;

                if (string.IsNullOrEmpty(fromPath) || !long.TryParse(fromRev, out peg)) break;
                current = repoRoot.TrimEnd('/') + fromPath;
            }

            return line;
        }
    }
}