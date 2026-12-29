using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;

namespace SVN.Core
{
    public sealed class SvnUpdateProgressUI
    {
        private const char BarFilled = '█';
        private const char BarEmpty = '░';
        private const int BarWidth = 40;
        private static readonly long RenderThrottleTicks = Stopwatch.Frequency / 10; // ~100 ms

        private readonly TMP_Text _target;
        private readonly object _syncLock = new object();

        private Dictionary<string, long> _sizes;
        private long _totalBytes;
        private long _repoTotalBytes;
        private long _estimatedWorkingCopyBytes;
        private long _doneBytes;

        private int _done;
        private int _total = -1;
        private int _conflicts;
        private string _lastDisplayLine = string.Empty;
        private string _lastProgressStr = string.Empty;
        private bool _finished;
        private long _lastRenderTimestamp;

        private string _lastContent = string.Empty;
        private int _sessionVersion;
        private CancellationTokenSource _autoClearCts;

        public SvnUpdateProgressUI(TMP_Text target)
        {
            _target = target;
        }

        public void SetTotal(int totalItems, long totalBytes, Dictionary<string, long> sizes)
        {
            SetTotal(totalItems, totalBytes, sizes, repoTotalBytes: 0, estimatedWorkingCopyBytes: 0);
        }

        public void SetTotal(int totalItems, long totalBytes, Dictionary<string, long> sizes, long repoTotalBytes)
        {
            SetTotal(totalItems, totalBytes, sizes, repoTotalBytes, estimatedWorkingCopyBytes: 0);
        }

        public void SetTotal(
            int totalItems,
            long totalBytes,
            Dictionary<string, long> sizes,
            long repoTotalBytes,
            long estimatedWorkingCopyBytes)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            string contentToSet;
            int version;

            lock (_syncLock)
            {
                CancelAutoClearLocked();
                _sessionVersion++;
                version = _sessionVersion;

                _finished = false;
                _done = 0;
                _conflicts = 0;
                _doneBytes = 0;
                _lastDisplayLine = string.Empty;
                _lastProgressStr = string.Empty;

                _total = totalItems > 0 ? totalItems : -1;
                _totalBytes = totalBytes > 0 ? totalBytes : 0;
                _repoTotalBytes = repoTotalBytes > 0 ? repoTotalBytes : _totalBytes;
                _estimatedWorkingCopyBytes = estimatedWorkingCopyBytes > 0 ? estimatedWorkingCopyBytes : 0;
                _sizes = (_totalBytes > 0 && sizes != null && sizes.Count > 0) ? sizes : null;

                _lastRenderTimestamp = Stopwatch.GetTimestamp();
                contentToSet = BuildContentLocked();
                _lastContent = contentToSet;
            }

            EnqueueText(contentToSet, version, onlyIfMatchesLast: false);
        }

        public void OnItem(string path, string displayLine, string progressStr, bool isConflict = false)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            string contentToSet = null;
            int version;

            lock (_syncLock)
            {
                if (_finished) return;
                version = _sessionVersion;

                _done++;
                if (isConflict) _conflicts++;

                if (_sizes != null && !string.IsNullOrEmpty(path))
                {
                    if (_sizes.TryGetValue(path, out long size) && size > 0)
                    {
                        _doneBytes = SaturatingAdd(_doneBytes, size);
                    }
                    else
                    {
                        string normalized = path.Replace('\\', '/');
                        if (!string.Equals(normalized, path, StringComparison.Ordinal) &&
                            _sizes.TryGetValue(normalized, out size) && size > 0)
                        {
                            _doneBytes = SaturatingAdd(_doneBytes, size);
                        }
                    }
                }

                _lastDisplayLine = SanitizeRichText(displayLine);
                _lastProgressStr = SanitizeRichText(progressStr);

                long now = Stopwatch.GetTimestamp();
                if ((now - _lastRenderTimestamp) < RenderThrottleTicks)
                    return;

                _lastRenderTimestamp = now;
                contentToSet = BuildContentLocked();
                _lastContent = contentToSet;
            }

            EnqueueText(contentToSet, version, onlyIfMatchesLast: false);
        }

        public void Finish()
        {
            if (SVNLogBridge.IsShuttingDown) return;

            string contentToSet;
            int version;
            CancellationToken token;

            lock (_syncLock)
            {
                if (_total > 0 && _done < _total) _done = _total;
                if (_totalBytes > 0 && _doneBytes < _totalBytes) _doneBytes = _totalBytes;
                _finished = true;

                _lastRenderTimestamp = Stopwatch.GetTimestamp();
                contentToSet = BuildContentLocked();
                _lastContent = contentToSet;

                CancelAutoClearLocked();
                _autoClearCts = new CancellationTokenSource();
                token = _autoClearCts.Token;
                version = _sessionVersion;
            }

            EnqueueText(contentToSet, version, onlyIfMatchesLast: false);
            _ = RemoveAfterDelayAsync(2500, version, contentToSet, token);
        }

        public void Clear()
        {
            int version;

            lock (_syncLock)
            {
                CancelAutoClearLocked();
                _sessionVersion++;
                version = _sessionVersion;
                _finished = true;
                _totalBytes = 0;
                _repoTotalBytes = 0;
                _estimatedWorkingCopyBytes = 0;
                _doneBytes = 0;
                _sizes = null;
                _lastContent = string.Empty;
            }

            EnqueueText(string.Empty, version, onlyIfMatchesLast: false);
        }

        public void FinishIncomplete(string reason)
        {
            string content;
            int version;

            lock (_syncLock)
            {
                CancelAutoClearLocked();
                _sessionVersion++;
                version = _sessionVersion;
                _finished = true;

                string safeReason = SanitizeRichText(string.IsNullOrWhiteSpace(reason) ? "ABORTED" : reason.Trim());
                string filesPart = _total > 0 ? $" ({_done}/{_total} files)" : $" ({_done} files)";

                string targetBytesPart = string.Empty;
                if (_totalBytes > 0)
                {
                    long doneBytes = Math.Min(_doneBytes, _totalBytes);
                    targetBytesPart = $", ~{FormatBytes(doneBytes)} / ~{FormatBytes(_totalBytes)}";
                }

                string metadataLine = BuildRepositoryMetadataLineLocked();
                string statusLine = $"<color={SVNColors.StatusDeleted}><b>[{safeReason} — CHECKOUT INCOMPLETE]</b></color>" +
                                    $"<color={SVNColors.Warning}>{filesPart}{targetBytesPart}</color>";

                content = string.IsNullOrEmpty(metadataLine)
                    ? statusLine
                    : statusLine + "\n" + metadataLine;

                _lastContent = content;
            }

            EnqueueText(content, version, onlyIfMatchesLast: false);
        }

        private async Task RemoveAfterDelayAsync(int delayMs, int expectedVersion, string expectedContent, CancellationToken token)
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            if (token.IsCancellationRequested || SVNLogBridge.IsShuttingDown)
                return;

            lock (_syncLock)
            {
                if (_sessionVersion != expectedVersion || !string.Equals(_lastContent, expectedContent, StringComparison.Ordinal))
                    return;

                _lastContent = string.Empty;
            }

            EnqueueText(string.Empty, expectedVersion, onlyIfMatchesLast: true, expectedContent: expectedContent);
        }

        private string BuildContentLocked()
        {
            string conflict = _conflicts > 0
                ? $" <color={SVNColors.StatusDeleted}><b>C:{_conflicts}</b></color>"
                : string.Empty;

            string line1;
            if (_totalBytes > 0)
            {
                long doneBytes = Math.Min(_doneBytes, _totalBytes);
                int pct = (int)Math.Min(100L, doneBytes * 100L / _totalBytes);
                int filled = ClampBarFill((int)Math.Round(BarWidth * doneBytes / (double)_totalBytes));

                string bar = $"<color={SVNColors.StatusModified}>{new string(BarFilled, filled)}</color>" +
                             $"<color={SVNColors.Metadata}>{new string(BarEmpty, BarWidth - filled)}</color>";
                string repoPart = _repoTotalBytes > 0 && _repoTotalBytes != _totalBytes
                    ? $" (repo ~{FormatBytes(_repoTotalBytes)})"
                    : string.Empty;
                string bytes = $" <color={SVNColors.StatusModified}>~{FormatBytes(doneBytes)} / ~{FormatBytes(_totalBytes)} ({pct}%){repoPart}</color>";
                line1 = $"{bar}{bytes}{conflict}";
            }
            else if (_total > 0)
            {
                int clampedDone = Math.Max(0, Math.Min(_done, _total));
                int pct = (int)Math.Min(100L, (long)clampedDone * 100L / _total);
                int filled = ClampBarFill((int)Math.Round(BarWidth * clampedDone / (double)_total));

                string bar = $"<color={SVNColors.StatusModified}>{new string(BarFilled, filled)}</color>" +
                             $"<color={SVNColors.Metadata}>{new string(BarEmpty, BarWidth - filled)}</color>";
                string repoPart = _repoTotalBytes > 0
                    ? $" <color={SVNColors.Metadata}>(repo ~{FormatBytes(_repoTotalBytes)})</color>"
                    : string.Empty;
                line1 = $"{bar} <color={SVNColors.StatusModified}>({pct}%)</color>{repoPart}{conflict}";
            }
            else
            {
                string bar = $"<color={SVNColors.Metadata}>{new string(BarEmpty, BarWidth)}</color>";
                string count = _done > 0
                    ? $" <color={SVNColors.StatusModified}>{_done} items</color>"
                    : string.Empty;
                string repoPart = _repoTotalBytes > 0
                    ? $" <color={SVNColors.Metadata}>(repo ~{FormatBytes(_repoTotalBytes)})</color>"
                    : string.Empty;
                line1 = $"{bar}{count}{repoPart}{conflict}";
            }

            string trimmedProgress = string.IsNullOrWhiteSpace(_lastProgressStr)
                ? string.Empty
                : _lastProgressStr.Trim().Trim('(', ')');

            string progressPart = string.IsNullOrEmpty(trimmedProgress)
                ? string.Empty
                : $" <color={SVNColors.FileHex}>({trimmedProgress})</color>";

            string filePart = string.IsNullOrEmpty(_lastDisplayLine)
                ? $"<color={SVNColors.StatusModified}>Preparing...</color>"
                : $"<b>[SVN]</b> <color={SVNColors.FileHex}>{_lastDisplayLine}</color>{progressPart}";

            return "\n" + line1 + "\n" + filePart;
        }

        private string BuildRepositoryMetadataLineLocked()
        {
            string repoPart = _repoTotalBytes > 0
                ? $"(repo ~{FormatBytes(_repoTotalBytes)})"
                : string.Empty;
            string workingCopyPart = _estimatedWorkingCopyBytes > 0
                ? $"(estimated working copy ~{FormatBytes(_estimatedWorkingCopyBytes)})"
                : string.Empty;

            if (string.IsNullOrEmpty(repoPart))
                return workingCopyPart;
            if (string.IsNullOrEmpty(workingCopyPart))
                return repoPart;

            return repoPart + " " + workingCopyPart;
        }

        private void EnqueueText(string content, int expectedVersion, bool onlyIfMatchesLast, string expectedContent = null)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            string safeContent = content ?? string.Empty;

            try
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (SVNLogBridge.IsShuttingDown) return;

                    TMP_Text text = _target;
                    if (text == null) return;

                    lock (_syncLock)
                    {
                        if (_sessionVersion != expectedVersion)
                            return;
                    }

                    if (onlyIfMatchesLast && !string.Equals(text.text, expectedContent, StringComparison.Ordinal))
                        return;

                    text.text = safeContent;
                });
            }
            catch
            {
                // Ignore dispatcher errors during application shutdown.
            }
        }

        private void CancelAutoClearLocked()
        {
            if (_autoClearCts == null) return;

            try { _autoClearCts.Cancel(); } catch { }
            try { _autoClearCts.Dispose(); } catch { }
            _autoClearCts = null;
        }

        private static int ClampBarFill(int value)
        {
            if (value < 0) return 0;
            return value > BarWidth ? BarWidth : value;
        }

        private static long SaturatingAdd(long a, long b)
        {
            if (b > 0 && a > long.MaxValue - b)
                return long.MaxValue;
            return a + b;
        }

        private static string SanitizeRichText(string input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;

            int lt = input.IndexOf('<');
            if (lt < 0 && input.IndexOf('>') < 0)
                return input;

            var sb = new StringBuilder(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '<' || c == '>')
                    continue;
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 B";
            if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb < 1024) return mb.ToString("F1", CultureInfo.InvariantCulture) + " MB";
            return (mb / 1024.0).ToString("F2", CultureInfo.InvariantCulture) + " GB";
        }
    }
}