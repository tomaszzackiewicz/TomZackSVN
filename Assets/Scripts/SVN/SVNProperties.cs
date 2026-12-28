using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;

namespace SVN.Core
{
    public sealed class SVNProperties : SVNBase, IDisposable
    {
        private const int PropertyTimeoutSeconds = 60;

        private CancellationTokenSource _operationCts;
        private int _disposed;

        public sealed class PropertyEntry
        {
            public string Name;
            public string Value;
        }

        public SVNProperties(SVNUI ui, SVNManager manager) : base(ui, manager) { }

        protected override TMP_Text GetConsole() =>
            svnUI?.LogText ?? svnUI?.CommitConsoleContent ?? svnUI?.DiffConsoleText;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _operationCts, null));
            GC.SuppressFinalize(this);
        }

        public void CancelOperation()
        {
            try { Volatile.Read(ref _operationCts)?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void LogBoth(string msg)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(msg)) return;
            SVNLogBridge.LogLine(msg);
            if (GetConsole() is TextMeshProUGUI console)
                SVNLogBridge.UpdateUIField(console, msg, "PROPS", true);
        }

        private void PostLog(string msg) => PostToMainThread(() =>
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            LogBoth(msg);
        });

        public async Task<IReadOnlyList<PropertyEntry>> ListPropertiesAsync(
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown)
                return Array.Empty<PropertyEntry>();

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
            {
                PostLog("<color=#FFAA00>Error:</color> Working Directory is not set!");
                return Array.Empty<PropertyEntry>();
            }

            if (!SVNShared.TryGetRelativePath(root, relativePath, out string safePath) ||
                string.IsNullOrWhiteSpace(safePath))
            {
                PostLog("<color=#FFAA00>Error:</color> Invalid path or outside working directory.");
                return Array.Empty<PropertyEntry>();
            }

            CancellationTokenSource timeoutCts = null;
            CancellationTokenSource linkedCts = null;
            CancellationTokenSource activeCts = null;

            try
            {
                activeCts = AttachOperationCts(cancellationToken, out timeoutCts, out linkedCts);
                if (Volatile.Read(ref _disposed) == 1)
                    return Array.Empty<PropertyEntry>();

                string escaped = SVNShared.EscapeSvnArg(safePath);
                string output = await SvnRunner.RunAsync(
                    $"proplist -v \"{escaped}\"", root, false, activeCts.Token).ConfigureAwait(false);

                return ParseProplistVerbose(output);
            }
            finally
            {
                DetachAndDisposeCts(activeCts, timeoutCts, linkedCts);
            }
        }

        public async Task ShowPropertiesInConsoleAsync(
            string relativePath,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            IReadOnlyList<PropertyEntry> props = Array.Empty<PropertyEntry>();
            string errorText = null;
            bool isUnversioned = false;

            try
            {
                props = await ListPropertiesAsync(relativePath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                errorText = "Properties operation cancelled or timed out.";
            }
            catch (Exception ex)
            {
                string msg = ex.Message ?? string.Empty;
                if (msg.IndexOf("is not under version control", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("W200005", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    isUnversioned = true;
                }
                else
                {
                    errorText = msg;
                }
            }

            var sb = new StringBuilder(256);
            sb.AppendLine($"<color=#00D0FF><b>SVN PROPERTIES:</b></color> {EscapeForTMP(relativePath)}");

            if (isUnversioned)
            {
                sb.AppendLine("<color=#E6EDF3>Not under version control (unversioned file).</color>");
            }
            else if (!string.IsNullOrWhiteSpace(errorText))
            {
                sb.AppendLine($"<color=#FF4444>Error:</color> {EscapeForTMP(errorText)}");
            }
            else if (props.Count == 0)
            {
                sb.AppendLine("<color=#E6EDF3>No properties set.</color>");
            }
            else
            {
                foreach (PropertyEntry entry in props)
                {
                    sb.AppendLine($"<color=#FFD800>{EscapeForTMP(entry.Name)}</color> = {EscapeForTMP(entry.Value)}");
                }
            }

            string report = sb.ToString().TrimEnd();
            PostToMainThread(() =>
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
                SVNLogBridge.LogLine(report);

                if (GetConsole() is TextMeshProUGUI console)
                    SVNLogBridge.UpdateUIField(console, report, "PROPS", true);
            });
        }

        public Task SetNeedsLockAsync(string relativePath, bool enabled, CancellationToken cancellationToken = default) =>
            enabled
                ? SetPropertyAsync(relativePath, "svn:needs-lock", "*", force: false, cancellationToken)
                : DeletePropertyAsync(relativePath, "svn:needs-lock", cancellationToken);

        public Task SetEolStyleAsync(
            string relativePath,
            string eolStyle,
            bool force = false,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(eolStyle))
                return DeletePropertyAsync(relativePath, "svn:eol-style", cancellationToken);

            string normalized = eolStyle.Trim().ToLowerInvariant();
            if (normalized != "native" && normalized != "lf" && normalized != "crlf" && normalized != "cr")
            {
                PostLog($"<color=#FFAA00>Invalid svn:eol-style:</color> '{EscapeForTMP(eolStyle)}'. Use native, LF, CRLF, or CR.");
                return Task.CompletedTask;
            }

            return SetPropertyAsync(relativePath, "svn:eol-style", normalized, force, cancellationToken);
        }

        public async Task SetPropertyAsync(
            string relativePath,
            string propName,
            string propValue,
            bool force = false,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (string.IsNullOrWhiteSpace(propName))
                return;

            if (!TryStart())
            {
                PostLog("<color=yellow>Properties operation already in progress.</color>");
                return;
            }

            CancellationTokenSource timeoutCts = null;
            CancellationTokenSource linkedCts = null;
            CancellationTokenSource activeCts = null;

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root))
                {
                    PostLog("<color=#FFAA00>Error:</color> Working Directory is not set!");
                    return;
                }

                if (!SVNShared.TryGetRelativePath(root, relativePath, out string safePath) ||
                    string.IsNullOrWhiteSpace(safePath))
                {
                    PostLog("<color=#FFAA00>Error:</color> Invalid path or outside working directory.");
                    return;
                }

                string safeName = SanitizePropertyName(propName);
                if (string.IsNullOrEmpty(safeName))
                {
                    PostLog("<color=#FFAA00>Error:</color> Invalid property name.");
                    return;
                }

                if (string.Equals(safeName, "svn:eol-style", StringComparison.OrdinalIgnoreCase) &&
                    IsLikelyBinary(Path.Combine(root, safePath)))
                {
                    PostLog("<color=#FFAA00>Skipped:</color> Refusing to set svn:eol-style on binary file.");
                    return;
                }

                activeCts = AttachOperationCts(cancellationToken, out timeoutCts, out linkedCts);
                if (Volatile.Read(ref _disposed) == 1)
                    return;

                string safeValue = (propValue ?? string.Empty)
                    .Replace("\r\n", "\n")
                    .Replace("\r", "\n")
                    .Replace("\"", "\\\"");
                string forceFlag = force ? " --force" : string.Empty;
                string escapedPath = SVNShared.EscapeSvnArg(safePath);

                await SvnRunner.RunAsync(
                    $"propset \"{safeName}\" \"{safeValue}\"{forceFlag} \"{escapedPath}\"",
                    root, false, activeCts.Token).ConfigureAwait(false);

                PostLog($"<color=green>[Props]</color> Set {EscapeForTMP(safeName)} on {EscapeForTMP(safePath)}");
                await RefreshStatusAfterChangeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                PostLog("<color=#8B0000>Properties operation cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                PostLog($"<color=#FF4444>Props error:</color> {EscapeForTMP(ex.Message)}");
            }
            finally
            {
                DetachAndDisposeCts(activeCts, timeoutCts, linkedCts);
                End();
            }
        }

        public async Task DeletePropertyAsync(
            string relativePath,
            string propName,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (string.IsNullOrWhiteSpace(propName))
                return;

            if (!TryStart())
            {
                PostLog("<color=yellow>Properties operation already in progress.</color>");
                return;
            }

            CancellationTokenSource timeoutCts = null;
            CancellationTokenSource linkedCts = null;
            CancellationTokenSource activeCts = null;

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root))
                {
                    PostLog("<color=#FFAA00>Error:</color> Working Directory is not set!");
                    return;
                }

                if (!SVNShared.TryGetRelativePath(root, relativePath, out string safePath) ||
                    string.IsNullOrWhiteSpace(safePath))
                {
                    PostLog("<color=#FFAA00>Error:</color> Invalid path or outside working directory.");
                    return;
                }

                string safeName = SanitizePropertyName(propName);
                if (string.IsNullOrEmpty(safeName))
                {
                    PostLog("<color=#FFAA00>Error:</color> Invalid property name.");
                    return;
                }

                activeCts = AttachOperationCts(cancellationToken, out timeoutCts, out linkedCts);
                if (Volatile.Read(ref _disposed) == 1)
                    return;

                string escapedPath = SVNShared.EscapeSvnArg(safePath);

                await SvnRunner.RunAsync(
                    $"propdel \"{safeName}\" \"{escapedPath}\"",
                    root, false, activeCts.Token).ConfigureAwait(false);

                if (string.Equals(safeName, "svn:needs-lock", StringComparison.OrdinalIgnoreCase))
                    ClearReadOnlyIfPresent(Path.Combine(root, safePath));

                PostLog($"<color=green>[Props]</color> Deleted {EscapeForTMP(safeName)} from {EscapeForTMP(safePath)}");
                await RefreshStatusAfterChangeAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                PostLog("<color=#8B0000>Properties operation cancelled or timed out.</color>");
            }
            catch (Exception ex)
            {
                PostLog($"<color=#FF4444>Props error:</color> {EscapeForTMP(ex.Message)}");
            }
            finally
            {
                DetachAndDisposeCts(activeCts, timeoutCts, linkedCts);
                End();
            }
        }

        private static string SanitizePropertyName(string propName)
        {
            if (string.IsNullOrWhiteSpace(propName)) return string.Empty;
            return propName
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty)
                .Replace("\"", string.Empty)
                .Trim();
        }

        private CancellationTokenSource AttachOperationCts(
            CancellationToken externalToken,
            out CancellationTokenSource timeoutCts,
            out CancellationTokenSource linkedCts)
        {
            timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(PropertyTimeoutSeconds));
            if (externalToken.CanBeCanceled)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, externalToken);
            }
            else
            {
                linkedCts = null;
            }

            CancellationTokenSource activeCts = linkedCts ?? timeoutCts;
            CancellationTokenSource previousCts = Interlocked.Exchange(ref _operationCts, activeCts);
            if (previousCts != null && !ReferenceEquals(previousCts, activeCts))
                SVNShared.CancelAndDisposeLater(previousCts);

            return activeCts;
        }

        private void DetachAndDisposeCts(
            CancellationTokenSource activeCts,
            CancellationTokenSource timeoutCts,
            CancellationTokenSource linkedCts)
        {
            if (activeCts != null)
                Interlocked.CompareExchange(ref _operationCts, null, activeCts);

            if (Volatile.Read(ref _disposed) == 1)
            {
                if (activeCts != null)
                    SVNShared.CancelAndDisposeLater(activeCts);
                if (timeoutCts != null && !ReferenceEquals(timeoutCts, activeCts))
                    SVNShared.CancelAndDisposeLater(timeoutCts);
            }
            else
            {
                try { linkedCts?.Dispose(); } catch (ObjectDisposedException) { }
                try { timeoutCts?.Dispose(); } catch (ObjectDisposedException) { }
            }
        }

        private async Task RefreshStatusAfterChangeAsync()
        {
            var manager = svnManager;
            if (manager == null) return;
            manager.DiskChangesDetected = true;
            await manager.RefreshStatus(force: true).ConfigureAwait(false);
        }

        private static IReadOnlyList<PropertyEntry> ParseProplistVerbose(string rawOutput)
        {
            var result = new List<PropertyEntry>();
            if (string.IsNullOrWhiteSpace(rawOutput))
                return result;

            string[] lines = rawOutput.Replace("\r\n", "\n").Split('\n');
            PropertyEntry current = null;
            var valueBuilder = new StringBuilder();

            foreach (string line in lines)
            {
                if (line.StartsWith("Properties on '", StringComparison.Ordinal))
                    continue;

                if (current == null && line.Length > 2 && line[0] == ' ' && line[1] == ' ' && line[2] != ' ')
                {
                    current = new PropertyEntry { Name = line.Trim() };
                    valueBuilder.Clear();
                    continue;
                }

                if (current != null &&
                    line.Length > 2 && line[0] == ' ' && line[1] == ' ' && line[2] != ' ' &&
                    !line.StartsWith("    ", StringComparison.Ordinal) &&
                    !line.TrimStart().Contains(" "))
                {
                    current.Value = valueBuilder.ToString().TrimEnd('\r', '\n');
                    result.Add(current);

                    current = new PropertyEntry { Name = line.Trim() };
                    valueBuilder.Clear();
                    continue;
                }

                if (current != null)
                {
                    string trimmed = line.StartsWith("    ", StringComparison.Ordinal) ? line.Substring(4) : line;
                    if (valueBuilder.Length > 0) valueBuilder.Append('\n');
                    valueBuilder.Append(trimmed);
                }
            }

            if (current != null)
            {
                current.Value = valueBuilder.ToString().TrimEnd('\r', '\n');
                result.Add(current);
            }

            return result;
        }

        private static bool IsLikelyBinary(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath)) return false;
                using var fs = File.OpenRead(fullPath);
                int toRead = (int)Math.Min(fs.Length, 4096);
                byte[] buffer = new byte[toRead];
                int read = fs.Read(buffer, 0, toRead);
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] == 0) return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void ClearReadOnlyIfPresent(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath)) return;
                FileAttributes attrs = File.GetAttributes(fullPath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(fullPath, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
            }
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }
    }
}
