using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    /// <summary>
    /// Polling SVN — FOCUS + ON-DEMAND (commity/rewizje).
    /// </summary>
    public class SVNPollingService : MonoBehaviour
    {
        private const int MaxCommitMessageLength = 120;
        private const int DisposalGraceDelayMs = 1000;

        private readonly object _stateLock = new object();
        private int _lastKnownRemoteRevision = -1;
        private string _lastValidWorkingDir = string.Empty;
        private int _isCheckingFlag;
        private volatile bool _isShuttingDown;

        private CancellationTokenSource _lifetimeCts;
        private CancellationTokenSource _currentCheckCts;

        public bool IsPaused { get; set; }

        [Header("Logging")]
        [Tooltip("Log debug info to file (not UI console)")]
        public bool showDebugLogs;

        private void Awake()
        {
            _isShuttingDown = false;
            _lifetimeCts = new CancellationTokenSource();
        }

        private void OnApplicationQuit()
        {
            _isShuttingDown = true;
            CancelCurrentCheck();

            // Wczesniej lifetime CTS byl anulowany dopiero w OnDestroy,
            // wiec check mogl jeszcze odpalic kolejne komendy svn
            // w trakcie zamykania aplikacji.
            try { _lifetimeCts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void OnDestroy()
        {
            _isShuttingDown = true;
            CancelCurrentCheck();

            CancellationTokenSource lifetime = Interlocked.Exchange(ref _lifetimeCts, null);
            CancellationTokenSource current = Interlocked.Exchange(ref _currentCheckCts, null);

            CancelAndDisposeDelayed(lifetime);
            CancelAndDisposeDelayed(current);
        }

        private static void CancelAndDisposeDelayed(CancellationTokenSource cts)
        {
            if (cts == null) return;

            try { cts.Cancel(); }
            catch (ObjectDisposedException) { return; }

            _ = Task.Run(async () =>
            {
                try { await Task.Delay(DisposalGraceDelayMs).ConfigureAwait(false); }
                catch { }

                try { cts.Dispose(); }
                catch { }
            });
        }

        public void ResetRevisionTracking()
        {
            lock (_stateLock)
            {
                _lastKnownRemoteRevision = -1;
                _lastValidWorkingDir = string.Empty;
            }
        }

        public void CancelCurrentCheck()
        {
            CancellationTokenSource current = Volatile.Read(ref _currentCheckCts);
            if (current == null) return;

            try { current.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public async Task CheckForRemoteCommitsAsync(CancellationToken token = default)
        {
            if (IsPaused || _isShuttingDown || SVNLogBridge.IsShuttingDown)
                return;

            if (Interlocked.Exchange(ref _isCheckingFlag, 1) == 1)
                return;

            CancellationTokenSource localCts = new CancellationTokenSource();
            CancellationTokenSource prevCts = Interlocked.Exchange(ref _currentCheckCts, localCts);

            if (prevCts != null)
            {
                try { prevCts.Cancel(); } catch { }
                try { prevCts.Dispose(); } catch { }
            }

            try
            {
                CancellationToken lifetimeToken = _lifetimeCts?.Token ?? CancellationToken.None;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    token, lifetimeToken, localCts.Token);

                await CheckForRemoteCommitsCoreAsync(linked.Token).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Lifetime CTS disposed during teardown.
            }
            finally
            {
                Interlocked.CompareExchange(ref _currentCheckCts, null, localCts);
                Interlocked.Exchange(ref _isCheckingFlag, 0);

                try { localCts.Dispose(); } catch { }
            }
        }

        private async Task CheckForRemoteCommitsCoreAsync(CancellationToken token)
        {
            try
            {
                if (ShouldAbort()) return;

                SVNManager manager = SVNManager.Instance;
                if (manager == null) return;

                string wd = manager.WorkingDir;
                if (string.IsNullOrEmpty(wd)) return;

                if (!Directory.Exists(wd) || !Directory.Exists(Path.Combine(wd, ".svn")))
                {
                    if (showDebugLogs && !ShouldAbort())
                        SVNLogBridge.LogToFile("[Polling] Skipped – no valid working copy.", "POLLING");
                    return;
                }

                lock (_stateLock)
                {
                    if (!string.Equals(wd, _lastValidWorkingDir, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastKnownRemoteRevision = -1;
                        _lastValidWorkingDir = wd;
                    }
                }

                await manager.CancelBackgroundTasksAsync().ConfigureAwait(false);
                if (ShouldAbort(token)) return;

                string revOutput = await SvnRunner.RunAsync(
                    "info -r HEAD --show-item last-changed-revision", wd, false, token).ConfigureAwait(false);

                if (ShouldAbort(token)) return;
                if (!int.TryParse((revOutput ?? string.Empty).Trim(), out int remoteRev))
                    return;

                bool shouldNotify = false;
                lock (_stateLock)
                {
                    if (_lastKnownRemoteRevision == -1)
                    {
                        _lastKnownRemoteRevision = remoteRev;
                        return;
                    }

                    if (remoteRev <= _lastKnownRemoteRevision)
                        return;

                    _lastKnownRemoteRevision = remoteRev;
                    shouldNotify = true;
                }

                if (!shouldNotify) return;

                string author = await FetchAuthorAsync(wd, token).ConfigureAwait(false);
                string localUser = manager.CurrentUserName;

                if (ShouldAbort(token)) return;

                bool isRemoteAuthor = !string.Equals(
                    author.Trim(),
                    (localUser ?? string.Empty).Trim(),
                    StringComparison.OrdinalIgnoreCase);

                if (isRemoteAuthor)
                {
                    string commitMsg = await FetchCleanCommitMessageAsync(wd, remoteRev, token).ConfigureAwait(false);
                    if (ShouldAbort(token)) return;

                    string safeAuthor = author;
                    int safeRev = remoteRev;
                    string safeMsg = commitMsg;

                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (ShouldAbort()) return;

                        if (SVNNotificationAudio.Instance != null)
                            SVNNotificationAudio.Instance.PlayCommitSound();

                        SVNLogBridge.ShowNotification(
                            $"<b>{safeAuthor}</b> committed changes!\n" +
                            $"Revision: <color=yellow>{safeRev}</color>\n" +
                            $"<i>\"{safeMsg}\"</i>");

                        if (SVNManager.Instance != null)
                            _ = SVNManager.Instance.RefreshStatus();
                    });
                }
                else
                {
                    if (showDebugLogs && !ShouldAbort())
                        SVNLogBridge.LogToFile($"[Polling] Local commit detected (Rev {remoteRev}).", "POLLING");

                    UnityMainThreadDispatcher.Enqueue(() =>
                    {
                        if (ShouldAbort()) return;
                        if (SVNManager.Instance != null)
                            _ = SVNManager.Instance.RefreshStatus();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                if (showDebugLogs && !ShouldAbort())
                    SVNLogBridge.LogToFile("[Polling] Cancelled.", "POLLING");
            }
            catch (Exception e)
            {
                if (ShouldAbort(token))
                {
                    if (showDebugLogs && !SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogToFile("[Polling] Ignored error during shutdown.", "POLLING");
                    return;
                }

                string msg = e.Message ?? string.Empty;
                if (msg.IndexOf("Code 1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    msg.IndexOf("no error output", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    SVNLogBridge.LogPollingError(1, msg, _isShuttingDown, token);
                    return;
                }

                SVNLogBridge.LogToFile($"[SVN Polling Error] {msg}", "ERROR");
            }
        }

        private bool ShouldAbort(CancellationToken token = default)
        {
            return _isShuttingDown ||
                   SVNLogBridge.IsShuttingDown ||
                   token.IsCancellationRequested ||
                   this == null;
        }

        private async Task<string> FetchAuthorAsync(string wd, CancellationToken token)
        {
            try
            {
                string output = await SvnRunner.RunAsync(
                    "info -r HEAD --show-item last-changed-author", wd, false, token).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(output) ? "Someone" : output.Trim();
            }
            catch
            {
                return "Someone";
            }
        }

        private async Task<string> FetchCleanCommitMessageAsync(string wd, int rev, CancellationToken token)
        {
            try
            {
                string logOutput = await SvnRunner.RunAsync(
                    $"log -r {rev} --incremental", wd, false, token).ConfigureAwait(false);

                return ParseCommitMessageBody(logOutput, MaxCommitMessageLength);
            }
            catch
            {
                return "No message.";
            }
        }

        private static string ParseCommitMessageBody(string logOutput, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(logOutput))
                return "No message.";

            ReadOnlySpan<char> span = logOutput.AsSpan();
            int firstLineEnd = span.IndexOf('\n');
            if (firstLineEnd < 0)
                return "No message.";

            ReadOnlySpan<char> body = span.Slice(firstLineEnd + 1);
            var sb = new StringBuilder(Math.Min(body.Length + 1, maxLength + 16));
            int pos = 0;

            while (pos < body.Length)
            {
                int nl = body.Slice(pos).IndexOf('\n');
                ReadOnlySpan<char> line = nl >= 0 ? body.Slice(pos, nl) : body.Slice(pos);
                line = line.Trim();

                if (!line.IsEmpty && !line.StartsWith("---".AsSpan()) && !line.StartsWith("===".AsSpan()))
                {
                    if (sb.Length > 0)
                        sb.Append(' ');
                    sb.Append(line);
                    if (sb.Length >= maxLength)
                        break;
                }

                if (nl < 0) break;
                pos += nl + 1;
            }

            string cleanMsg = sb.ToString().Trim();
            if (string.IsNullOrEmpty(cleanMsg))
                return "No message.";

            if (cleanMsg.Length <= maxLength)
                return cleanMsg;

            return cleanMsg.Substring(0, maxLength - 3) + "...";
        }
    }
}
