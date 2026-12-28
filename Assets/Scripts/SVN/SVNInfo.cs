using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;

namespace SVN.Core
{
    public sealed class SVNInfo : SVNBase, IDisposable
    {
        private const int InfoTimeoutSeconds = 60;

        private CancellationTokenSource _operationCts;
        private int _disposed;

        public sealed class InfoReport
        {
            public string Path;
            public string Url;
            public string RelativeUrl;
            public string NodeKind;
            public string Schedule;
            public string Revision;
            public string LastChangedAuthor;
            public string LastChangedRev;
            public string LastChangedDate;
            public string Checksum;
            public string LockToken;
            public string LockOwner;
            public string LockCreated;
            public string LockExpires;
            public string LockComment;
            public bool IsUnversioned;
            public string Error;
        }

        public SVNInfo(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        protected override TMP_Text GetConsole() =>
            svnUI?.LogText ?? svnUI?.CommitConsoleContent ?? svnUI?.DiffConsoleText;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _operationCts, null));
        }

        public void CancelOperation()
        {
            try { Volatile.Read(ref _operationCts)?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public async Task<InfoReport> GetInfoAsync(
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) == 1)
            {
                return new InfoReport
                {
                    Path = relativePath,
                    Error = "SVNInfo has been disposed."
                };
            }

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
            {
                return new InfoReport
                {
                    Path = relativePath,
                    Error = "Working Directory is not set!"
                };
            }

            if (!SVNShared.TryGetRelativePath(root, relativePath, out string safePath) ||
                string.IsNullOrWhiteSpace(safePath))
            {
                return new InfoReport
                {
                    Path = relativePath,
                    Error = "Invalid path or outside working directory."
                };
            }

            CancellationTokenSource timeoutCts = null;
            CancellationTokenSource linkedCts = null;
            CancellationTokenSource activeCts = null;

            try
            {
                timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(InfoTimeoutSeconds));
                if (cancellationToken.CanBeCanceled)
                {
                    linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);
                    activeCts = linkedCts;
                }
                else
                {
                    activeCts = timeoutCts;
                }

                CancellationTokenSource previousCts = Interlocked.Exchange(ref _operationCts, activeCts);
                if (previousCts != null && !ReferenceEquals(previousCts, activeCts))
                    SVNShared.CancelAndDisposeLater(previousCts);

                if (Volatile.Read(ref _disposed) == 1)
                {
                    return new InfoReport
                    {
                        Path = safePath,
                        Error = "SVNInfo has been disposed."
                    };
                }

                string escaped = SVNShared.EscapeSvnArg(safePath);
                string output = await SvnRunner.RunAsync(
                    $"info \"{escaped}\"", root, false, activeCts.Token).ConfigureAwait(false);

                return ParseSvnInfo(output, safePath);
            }
            catch (OperationCanceledException)
            {
                return new InfoReport
                {
                    Path = safePath,
                    Error = "Info operation cancelled or timed out."
                };
            }
            catch (Exception ex)
            {
                string msg = ex.Message ?? string.Empty;
                bool unversioned =
                    msg.IndexOf("is not under version control", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("W155010", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("W200005", StringComparison.OrdinalIgnoreCase) >= 0;

                return new InfoReport
                {
                    Path = safePath,
                    IsUnversioned = unversioned,
                    Error = unversioned ? null : msg
                };
            }
            finally
            {
                if (activeCts != null)
                    Interlocked.CompareExchange(ref _operationCts, null, activeCts);

                if (Volatile.Read(ref _disposed) == 1)
                {
                    if (activeCts != null)
                        SVNShared.CancelAndDisposeLater(activeCts);
                }
                else
                {
                    try { linkedCts?.Dispose(); } catch (ObjectDisposedException) { }
                    try { timeoutCts?.Dispose(); } catch (ObjectDisposedException) { }
                }
            }
        }

        public async Task ShowInfoInConsoleAsync(
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) == 1) return;

            InfoReport report = await GetInfoAsync(relativePath, cancellationToken).ConfigureAwait(false);

            var sb = new StringBuilder(384);
            sb.AppendLine($"<color=#00D0FF><b>SVN INFO:</b></color> {EscapeForTMP(report.Path ?? relativePath)}");

            if (report.IsUnversioned)
            {
                sb.AppendLine("<color=#FFB84D>Not under version control (unversioned file).</color>");
            }
            else if (!string.IsNullOrWhiteSpace(report.Error))
            {
                sb.AppendLine($"<color=#FF5555>Error:</color> {EscapeForTMP(report.Error)}");
            }
            else
            {
                AppendField(sb, "Kind", report.NodeKind);
                AppendField(sb, "Schedule", report.Schedule);
                AppendField(sb, "Revision", report.Revision);
                AppendField(sb, "Last Changed Rev", report.LastChangedRev);
                AppendField(sb, "Last Changed Author", report.LastChangedAuthor);
                AppendField(sb, "Last Changed Date", report.LastChangedDate);
                AppendField(sb, "Checksum", report.Checksum);
                AppendField(sb, "URL", report.Url);

                if (!string.IsNullOrWhiteSpace(report.LockOwner) || !string.IsNullOrWhiteSpace(report.LockToken))
                {
                    sb.AppendLine("<color=#FFD800><b>Lock:</b></color>");
                    AppendField(sb, "  Owner", report.LockOwner);
                    AppendField(sb, "  Created", report.LockCreated);
                    AppendField(sb, "  Expires", report.LockExpires);
                    AppendField(sb, "  Comment", report.LockComment);
                }
                else
                {
                    sb.AppendLine("<color=#D0D7DE>Lock: none</color>");
                }
            }

            string text = sb.ToString().TrimEnd();
            PostToMainThread(() =>
            {
                if (SVNLogBridge.IsShuttingDown || Volatile.Read(ref _disposed) == 1) return;
                SVNLogBridge.LogLine(text);

                if (GetConsole() is TextMeshProUGUI console)
                    SVNLogBridge.UpdateUIField(console, text, "INFO", true);
            });
        }

        private static void AppendField(StringBuilder sb, string label, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            sb.AppendLine($"<color=#D0D7DE>{EscapeForTMP(label)}:</color> {EscapeForTMP(value)}");
        }

        private static InfoReport ParseSvnInfo(string rawOutput, string fallbackPath)
        {
            var report = new InfoReport { Path = fallbackPath };
            if (string.IsNullOrWhiteSpace(rawOutput))
                return report;

            string[] lines = rawOutput.Replace("\r\n", "\n").Split('\n');
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string currentKey = null;
            var commentBuilder = new StringBuilder();
            bool readingComment = false;

            foreach (string rawLine in lines)
            {
                if (readingComment)
                {
                    if (rawLine.StartsWith("  ") || rawLine.StartsWith("\t"))
                    {
                        if (commentBuilder.Length > 0) commentBuilder.Append(' ');
                        commentBuilder.Append(rawLine.Trim());
                        continue;
                    }
                    readingComment = false;
                }

                int colonIdx = rawLine.IndexOf(':');
                if (colonIdx > 0)
                {
                    string key = rawLine.Substring(0, colonIdx).Trim();
                    string val = rawLine.Substring(colonIdx + 1).Trim();

                    if (string.Equals(key, "Lock Comment", StringComparison.OrdinalIgnoreCase))
                    {
                        readingComment = true;
                        commentBuilder.Clear();
                        if (!string.IsNullOrEmpty(val))
                            commentBuilder.Append(val);
                        continue;
                    }

                    fields[key] = val;
                    currentKey = key;
                }
                else if (currentKey != null && fields.ContainsKey(currentKey))
                {
                    fields[currentKey] += " " + rawLine.Trim();
                }
            }

            if (fields.TryGetValue("Path", out var p) && !string.IsNullOrWhiteSpace(p)) report.Path = p;
            fields.TryGetValue("URL", out report.Url);
            fields.TryGetValue("Relative URL", out report.RelativeUrl);
            fields.TryGetValue("Node Kind", out report.NodeKind);
            fields.TryGetValue("Schedule", out report.Schedule);
            fields.TryGetValue("Revision", out report.Revision);
            fields.TryGetValue("Last Changed Author", out report.LastChangedAuthor);
            fields.TryGetValue("Last Changed Rev", out report.LastChangedRev);
            fields.TryGetValue("Last Changed Date", out report.LastChangedDate);
            fields.TryGetValue("Checksum", out report.Checksum);
            fields.TryGetValue("Lock Token", out report.LockToken);
            fields.TryGetValue("Lock Owner", out report.LockOwner);
            fields.TryGetValue("Lock Created", out report.LockCreated);
            fields.TryGetValue("Lock Expires", out report.LockExpires);

            if (commentBuilder.Length > 0)
                report.LockComment = commentBuilder.ToString().Trim();

            return report;
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }
    }
}
