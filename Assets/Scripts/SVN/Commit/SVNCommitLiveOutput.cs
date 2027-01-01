using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public sealed class SVNCommitLiveOutput
    {
        private readonly SVNUI _ui;
        private readonly SVNManager _manager;
        private readonly SVNCommitUi _uiHelper;
        private readonly Func<bool> _isInactive;

        private readonly object _sync = new object();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private int _generation;
        private string _rootNormalized;

        private int _commitFilesProcessed;
        private int _commitFilesTotal;

        private int _commitAddedCount;
        private int _commitDeletedCount;
        private int _commitUpdatedCount;
        private int _commitReplacedCount;

        private readonly List<SendingEntry> _transactionCandidates =
            new List<SendingEntry>(256);

        private long _transactionCandidateTotalBytes;

        private string _lastSendingFilePath;
        private string _lastSendingLetter;
        private int _lastSendingCount;
        private int _lastSendingTotal;

        private CommitPhase _phase = CommitPhase.None;
        private bool _seenCommitOutput;
        private bool _transmittingPhaseLogged;
        private bool _committingPhaseLogged;
        private int _transmittingDots;

        private string _lastActionKey;
        private long _lastActionTick;

        private string _lastErrorLine;
        private long _lastErrorTick;

        private string _lastCommittedLine;
        private long _lastCommittedTick;

        private long _lastSendingUiTick;
        private long _lastTransmittingUiTick;

        private float _lastProgressValue;
        private int _lastProgressPercent = -1;

        private const int SendingUiThrottleMs = 50;
        private const int TransmittingUiThrottleMs = 150;
        private const int DuplicateLineWindowMs = 1000;

        private const float ProgressSendingPhaseMax = 0.40f;
        private const float ProgressTransmittingPhase = 0.98f;
        private const float ProgressCommittingPhase = 0.99f;

        private static readonly string[] BannerPhrases =
        {
            "restricted access",
            "unauthorized access",
            "prosecution",
            "monitoring",
            "by continuing, you consent",
            "strictly prohibited",
            "all activity on this system",
            "warning! you are entering",
            "you consent to monitoring",
            "entering a restricted"
        };

        public SVNCommitLiveOutput(
            SVNUI ui,
            SVNManager manager,
            SVNCommitUi uiHelper,
            Func<bool> isInactive)
        {
            _ui = ui;
            _manager = manager;
            _uiHelper = uiHelper;
            _isInactive = isInactive ?? (() => false);
        }

        public void Reset()
        {
            lock (_sync)
            {
                ResetStateLocked(clearRoot: true);
            }
        }

        public void SetRoot(string root)
        {
            string normalizedRoot = NormalizeRootLocal(root);

            lock (_sync)
            {
                bool rootChanged = !string.Equals(
                    _rootNormalized ?? string.Empty,
                    normalizedRoot ?? string.Empty,
                    StringComparison.OrdinalIgnoreCase);

                if (rootChanged && _commitFilesProcessed > 0)
                    ResetStateLocked(clearRoot: true);

                _rootNormalized = normalizedRoot;
            }
        }

        public void SetProgressCounters(int processed, int total)
        {
            int safeProcessed = Math.Max(0, processed);
            int safeTotal = Math.Max(0, total);

            lock (_sync)
            {
                // RunCommitProcessAsync moze zostac wywolane ponownie
                // bez Reset() w operacji. Zerowy processed po poprzednich
                // liniach oznacza nowa sesje, nie cofniecie licznika.
                if (safeProcessed == 0 && _commitFilesProcessed > 0)
                    ResetStateLocked(clearRoot: false);

                _commitFilesProcessed = safeProcessed;
                _commitFilesTotal = safeTotal;
            }
        }

        public void ProcessLine(string rawLine)
        {
            if (string.IsNullOrWhiteSpace(rawLine) || IsInactiveSafe())
                return;

            lock (_sync)
            {
                if (rawLine.IndexOf('\r') < 0 && rawLine.IndexOf('\n') < 0)
                {
                    ProcessSingleCommitLineLocked(rawLine);
                    return;
                }

                string[] segments = rawLine.Split(
                    new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries);

                for (int i = 0; i < segments.Length; i++)
                    ProcessSingleCommitLineLocked(segments[i]);
            }
        }

        #region Line Processing

        private void ProcessSingleCommitLineLocked(string rawSegment)
        {
            string line = SanitizeLine(rawSegment);
            if (string.IsNullOrWhiteSpace(line))
                return;

            if (line.StartsWith("[SVN ERROR]", StringComparison.OrdinalIgnoreCase))
                line = line.Substring("[SVN ERROR]".Length).Trim();

            if (string.IsNullOrWhiteSpace(line))
                return;

            if (TryParseActionLine(line, out string actionLetter, out string rawPath))
            {
                ProcessActionLineLocked(actionLetter, rawPath);
                return;
            }

            if (line.StartsWith(
                    "Transmitting file data",
                    StringComparison.OrdinalIgnoreCase))
            {
                ProcessTransmittingLineLocked(line);
                return;
            }

            if (TryParseTransmittingContinuation(
                    line,
                    out int continuationDots,
                    out bool continuationDone))
            {
                ProcessTransmittingDotsLocked(
                    _transmittingDots + continuationDots,
                    continuationDone);
                return;
            }

            if (line.StartsWith(
                    "Committing transaction",
                    StringComparison.OrdinalIgnoreCase))
            {
                ProcessCommittingLineLocked();
                return;
            }

            if (IsCommittedRevisionLine(line))
            {
                ProcessCommittedLineLocked(line);
                return;
            }

            if (IsErrorOrWarningLine(line))
            {
                ProcessErrorLineLocked(line);
                return;
            }

            if (!_seenCommitOutput &&
                (IsDecorativeLine(line) || IsBannerLine(line)))
            {
                return;
            }

            _lastActionKey = null;
            _lastErrorLine = null;
        }

        private void ProcessActionLineLocked(string actionLetter, string rawPath)
        {
            string root = GetRootLocked();

            NormalizeDisplayPath(
                root,
                rawPath,
                out string displayPath,
                out string canonicalPath,
                out bool isInsideRoot);

            if (string.IsNullOrWhiteSpace(displayPath))
                return;

            long nowMs = _clock.ElapsedMilliseconds;
            string actionKey = actionLetter + "|" + displayPath;

            // PumpStreamAsync potrafi wyslac snapshot tej samej linii
            // przed finalnym segmentem zakonczonym newline.
            if (string.Equals(_lastActionKey, actionKey, StringComparison.OrdinalIgnoreCase) &&
                nowMs - _lastActionTick <= DuplicateLineWindowMs)
            {
                return;
            }

            _lastActionKey = actionKey;
            _lastActionTick = nowMs;
            _lastErrorLine = null;
            _seenCommitOutput = true;

            if (_phase == CommitPhase.Committing ||
                _phase == CommitPhase.Committed)
            {
                StartNewTransactionLocked();
            }

            _phase = CommitPhase.Sending;

            switch (actionLetter)
            {
                case "A":
                    _commitAddedCount++;
                    break;
                case "D":
                    _commitDeletedCount++;
                    break;
                case "R":
                    _commitReplacedCount++;
                    break;
                default:
                    actionLetter = "M";
                    _commitUpdatedCount++;
                    break;
            }

            _commitFilesProcessed++;

            int current = _commitFilesProcessed;
            int total = _commitFilesTotal;
            int displayTotal = Math.Max(total, current);

            long size = 0;
            bool isTransmittingCandidate = false;

            if (actionLetter != "D" &&
                isInsideRoot &&
                !string.IsNullOrWhiteSpace(canonicalPath) &&
                canonicalPath != ".")
            {
                size = TryGetFileSize(root, canonicalPath, out bool isRegularFile);
                isTransmittingCandidate = isRegularFile;
            }

            if (isTransmittingCandidate)
            {
                _transactionCandidateTotalBytes += Math.Max(0, size);

                _transactionCandidates.Add(new SendingEntry
                {
                    Path = displayPath,
                    Letter = actionLetter,
                    Size = Math.Max(0, size),
                    ActionIndex = current,
                    CandidatePrefixBytes = _transactionCandidateTotalBytes
                });
            }

            _lastSendingFilePath = displayPath;
            _lastSendingLetter = actionLetter;
            _lastSendingCount = current;
            _lastSendingTotal = displayTotal;

            float targetProgress = total > 0
                ? 0.02f + Math.Min(1f, (float)current / total) *
                  (ProgressSendingPhaseMax - 0.02f)
                : 0.02f + current / (current + 50f) *
                  (ProgressSendingPhaseMax - 0.02f);

            UpdateProgressLocked(targetProgress);

            bool isFinal = total > 0 && current >= total;
            if (!isFinal && nowMs - _lastSendingUiTick < SendingUiThrottleMs)
                return;

            _lastSendingUiTick = nowMs;

            string stats = BuildLiveStatsLineLocked();
            string letterHex = GetActionLetterHexSafe(actionLetter);
            string counterPart = displayTotal > 0
                ? $"[{current}/{displayTotal}]"
                : $"[{current}]";
            string statsPart = string.IsNullOrEmpty(stats)
                ? string.Empty
                : $" | {stats}";

            PostCurrentFileTextLocked(
                $"<color={letterHex}><b>[{actionLetter}]</b></color> " +
                $"<color={SVNColors.Info}>{counterPart}</color> " +
                $"<color={SVNColors.Info}>{EscapeRichText(TruncateMiddle(displayPath, 180))}</color>" +
                statsPart);
        }

        private void ProcessTransmittingLineLocked(string line)
        {
            _seenCommitOutput = true;
            _lastActionKey = null;
            _lastErrorLine = null;

            if (_phase == CommitPhase.Committing ||
                _phase == CommitPhase.Committed)
            {
                StartNewTransactionLocked();
            }

            _phase = CommitPhase.Transmitting;

            if (!_transmittingPhaseLogged)
            {
                _transmittingPhaseLogged = true;
                LogLocked($"<color={SVNColors.Header}>Transmitting data...</color>");
            }

            string rest = line.Substring("Transmitting file data".Length);
            int dots = CountDots(rest);
            bool done = rest.IndexOf("done", StringComparison.OrdinalIgnoreCase) >= 0;

            ProcessTransmittingDotsLocked(dots, done);
        }

        private void ProcessTransmittingDotsLocked(int dots, bool done)
        {
            if (_phase != CommitPhase.Transmitting)
                return;

            int candidateCount = _transactionCandidates.Count;

            if (done)
                dots = Math.Max(dots, Math.Max(candidateCount, 1));

            if (dots <= 0)
                return;

            if (dots < _transmittingDots)
                return;

            if (dots == _transmittingDots && !done)
                return;

            _transmittingDots = dots;

            long bytesTotal = _transactionCandidateTotalBytes;
            long bytesSent = 0;
            SendingEntry currentEntry = null;

            if (candidateCount > 0)
            {
                int candidateIndex = Math.Min(dots - 1, candidateCount - 1);
                currentEntry = _transactionCandidates[candidateIndex];
                bytesSent = dots >= candidateCount
                    ? bytesTotal
                    : currentEntry.CandidatePrefixBytes;
            }

            float fraction;
            if (done)
            {
                fraction = 1f;
            }
            else if (bytesTotal > 0)
            {
                fraction = Math.Min(1f, (float)bytesSent / bytesTotal);
            }
            else if (candidateCount > 0)
            {
                fraction = Math.Min(1f, (float)dots / candidateCount);
            }
            else
            {
                fraction = 1f;
            }

            float progress = ProgressSendingPhaseMax +
                             fraction *
                             (ProgressTransmittingPhase - ProgressSendingPhaseMax);

            UpdateProgressLocked(progress);

            long nowMs = _clock.ElapsedMilliseconds;
            bool isFinal = done || (candidateCount > 0 && dots >= candidateCount);

            if (!isFinal && nowMs - _lastTransmittingUiTick < TransmittingUiThrottleMs)
                return;

            _lastTransmittingUiTick = nowMs;

            string currentFile = currentEntry?.Path ?? _lastSendingFilePath;
            string currentLetter = currentEntry?.Letter ?? _lastSendingLetter ?? "M";
            int currentIndex = currentEntry?.ActionIndex ?? _lastSendingCount;
            int displayTotal = Math.Max(
                _lastSendingTotal,
                Math.Max(_commitFilesTotal, _commitFilesProcessed));

            string bytesPart;
            if (bytesTotal > 0)
            {
                int percent = (int)Math.Min(
                    100,
                    bytesSent * 100 / Math.Max(1, bytesTotal));

                bytesPart =
                    $"{FormatBytes(bytesSent)} / {FormatBytes(bytesTotal)} ({percent}%)";
            }
            else
            {
                int transmittedCount = candidateCount > 0
                    ? Math.Min(dots, candidateCount)
                    : dots;

                bytesPart = $"{transmittedCount} transmitted";
            }

            string stats = BuildLiveStatsLineLocked();
            string statsPart = string.IsNullOrEmpty(stats)
                ? string.Empty
                : $" | {stats}";

            if (!string.IsNullOrEmpty(currentFile))
            {
                string counterPart = displayTotal > 0
                    ? $"[{currentIndex}/{displayTotal}]"
                    : $"[{currentIndex}]";

                string letterHex = GetActionLetterHexSafe(currentLetter);

                PostCurrentFileTextLocked(
                    $"<color={SVNColors.Header}><b>Sending:</b></color> " +
                    $"<color={letterHex}>[{currentLetter}]</color> " +
                    $"<color={SVNColors.Info}>{counterPart}</color> " +
                    $"<color={SVNColors.Info}>{EscapeRichText(TruncateMiddle(currentFile, 180))}</color>  " +
                    $"<color={SVNColors.Accent}><b>{EscapeRichText(bytesPart)}</b></color>" +
                    statsPart);
            }
            else
            {
                PostCurrentFileTextLocked(
                    $"<color={SVNColors.Header}><b>Uploading data to server...</b></color>  " +
                    $"<color={SVNColors.Accent}><b>{EscapeRichText(bytesPart)}</b></color>" +
                    statsPart);
            }
        }

        private void ProcessCommittingLineLocked()
        {
            _seenCommitOutput = true;
            _lastActionKey = null;
            _lastErrorLine = null;

            if (_phase == CommitPhase.Committing && _committingPhaseLogged)
                return;

            _phase = CommitPhase.Committing;
            _committingPhaseLogged = true;

            UpdateProgressLocked(ProgressCommittingPhase);
            LogLocked($"<color={SVNColors.Warning}><b>Finalizing commit...</b></color>");

            string stats = BuildLiveStatsLineLocked();
            string statsPart = string.IsNullOrEmpty(stats)
                ? string.Empty
                : $" | {stats}";

            if (!string.IsNullOrEmpty(_lastSendingFilePath))
            {
                string letter = _lastSendingLetter ?? "M";
                string letterHex = GetActionLetterHexSafe(letter);
                int displayTotal = Math.Max(
                    _lastSendingTotal,
                    Math.Max(_commitFilesTotal, _commitFilesProcessed));

                string counterPart = displayTotal > 0
                    ? $"[{_lastSendingCount}/{displayTotal}]"
                    : $"[{_lastSendingCount}]";

                PostCurrentFileTextLocked(
                    $"<color={SVNColors.Warning}><b>Finalizing:</b></color> " +
                    $"<color={letterHex}>[{letter}]</color> " +
                    $"<color={SVNColors.Info}>{counterPart}</color> " +
                    $"<color={SVNColors.Info}>{EscapeRichText(TruncateMiddle(_lastSendingFilePath, 180))}</color>  " +
                    $"<color={SVNColors.Warning}><b>Finalizing...</b></color>" +
                    statsPart);
            }
            else
            {
                PostCurrentFileTextLocked(
                    $"<color={SVNColors.Warning}><b>Finalizing commit transaction...</b></color>" +
                    statsPart);
            }
        }

        private void ProcessCommittedLineLocked(string line)
        {
            long nowMs = _clock.ElapsedMilliseconds;

            if (_phase == CommitPhase.Committed &&
                string.Equals(_lastCommittedLine, line, StringComparison.OrdinalIgnoreCase) &&
                nowMs - _lastCommittedTick <= DuplicateLineWindowMs)
            {
                return;
            }

            _seenCommitOutput = true;
            _lastActionKey = null;
            _lastErrorLine = null;
            _lastCommittedLine = line;
            _lastCommittedTick = nowMs;
            _phase = CommitPhase.Committed;

            UpdateProgressLocked(1.0f, force: true);

            string displayLine = FormatCommittedRevisionLine(line);
            string stats = BuildLiveStatsLineLocked();

            LogLocked(
                $"<color={SVNColors.Success}><b>[SUCCESS] {EscapeRichText(displayLine)}</b></color>");

            if (_commitFilesProcessed > 0)
            {
                string statsPart = string.IsNullOrEmpty(stats)
                    ? string.Empty
                    : $" - {stats}";

                LogLocked(
                    $"<color={SVNColors.Success}>Items committed: <b>{_commitFilesProcessed}</b></color>{statsPart}");
            }

            string currentStatsPart = string.IsNullOrEmpty(stats)
                ? string.Empty
                : $" | {stats}";

            PostCurrentFileTextLocked(
                $"<color={SVNColors.Success}><b>Success:</b></color> " +
                $"<color={SVNColors.Success}>{EscapeRichText(displayLine)}</color>" +
                currentStatsPart);

            // Kolejna transakcja externala zaczyna kropki od zera.
            _transactionCandidates.Clear();
            _transactionCandidateTotalBytes = 0;
            _transmittingDots = 0;
            _transmittingPhaseLogged = false;
            _committingPhaseLogged = false;
        }

        private void ProcessErrorLineLocked(string line)
        {
            long nowMs = _clock.ElapsedMilliseconds;

            if (string.Equals(_lastErrorLine, line, StringComparison.OrdinalIgnoreCase) &&
                nowMs - _lastErrorTick <= DuplicateLineWindowMs)
            {
                return;
            }

            _seenCommitOutput = true;
            _lastActionKey = null;
            _lastErrorLine = line;
            _lastErrorTick = nowMs;

            LogLocked(
                $"<color={SVNColors.Error}><b>{EscapeRichText(TruncateEnd(line, 500))}</b></color>");
        }

        #endregion

        #region Parsing

        private static bool TryParseActionLine(
            string line,
            out string actionLetter,
            out string rawPath)
        {
            actionLetter = null;
            rawPath = null;

            int separator = -1;
            for (int i = 0; i < line.Length; i++)
            {
                if (char.IsWhiteSpace(line[i]))
                {
                    separator = i;
                    break;
                }
            }

            if (separator <= 0 || separator >= line.Length - 1)
                return false;

            string action = line.Substring(0, separator).Trim();

            if (string.Equals(action, "Sending", StringComparison.OrdinalIgnoreCase))
                actionLetter = "M";
            else if (string.Equals(action, "Adding", StringComparison.OrdinalIgnoreCase))
                actionLetter = "A";
            else if (string.Equals(action, "Deleting", StringComparison.OrdinalIgnoreCase))
                actionLetter = "D";
            else if (string.Equals(action, "Replacing", StringComparison.OrdinalIgnoreCase))
                actionLetter = "R";
            else
                return false;

            rawPath = line.Substring(separator + 1).Trim();

            // SVN oznacza dodawany plik binarny jako:
            // Adding  (bin)  Assets/Foo.bin
            if (rawPath.StartsWith("(bin)", StringComparison.OrdinalIgnoreCase) &&
                (rawPath.Length == 5 || char.IsWhiteSpace(rawPath[5])))
            {
                rawPath = rawPath.Substring(5).Trim();
            }

            rawPath = StripSurroundingQuotes(rawPath);

            return !string.IsNullOrWhiteSpace(rawPath);
        }

        private static bool TryParseTransmittingContinuation(
            string line,
            out int dots,
            out bool done)
        {
            dots = 0;
            done = false;

            string value = line.Trim();

            if (string.Equals(value, "done", StringComparison.OrdinalIgnoreCase))
            {
                done = true;
                return true;
            }

            int i = 0;
            while (i < value.Length && value[i] == '.')
            {
                dots++;
                i++;
            }

            if (dots == 0)
                return false;

            string rest = value.Substring(i).Trim();

            if (rest.Length == 0)
                return true;

            if (string.Equals(rest, "done", StringComparison.OrdinalIgnoreCase))
            {
                done = true;
                return true;
            }

            dots = 0;
            return false;
        }

        private static bool IsCommittedRevisionLine(string line)
        {
            return line.StartsWith(
                       "Committed revision",
                       StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith(
                       "External committed revision",
                       StringComparison.OrdinalIgnoreCase);
        }

        private static string FormatCommittedRevisionLine(string line)
        {
            const string marker = "revision";
            int markerIndex = line.IndexOf(
                marker,
                StringComparison.OrdinalIgnoreCase);

            if (markerIndex < 0)
                return TruncateEnd(line, 200);

            string rest = line.Substring(markerIndex + marker.Length).Trim();
            string revision = rest.TrimEnd('.').Trim();

            bool numeric = revision.Length > 0;
            for (int i = 0; i < revision.Length; i++)
            {
                if (!char.IsDigit(revision[i]))
                {
                    numeric = false;
                    break;
                }
            }

            if (!numeric)
                return TruncateEnd(line, 200);

            bool external = line.StartsWith(
                "External",
                StringComparison.OrdinalIgnoreCase);

            return external
                ? $"External committed revision {revision}."
                : $"Committed revision {revision}.";
        }

        private static bool IsErrorOrWarningLine(string line)
        {
            return line.StartsWith("svn:", StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith("Error", StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith("Warning", StringComparison.OrdinalIgnoreCase) ||
                   line.StartsWith("svn warning", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBannerLine(string line)
        {
            for (int i = 0; i < BannerPhrases.Length; i++)
            {
                if (line.IndexOf(
                        BannerPhrases[i],
                        StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsDecorativeLine(string line)
        {
            if (line.Length <= 3)
                return false;

            const string decorative = "@*#=-_/\\|";
            int decorativeCount = 0;

            for (int i = 0; i < line.Length; i++)
            {
                if (decorative.IndexOf(line[i]) >= 0)
                    decorativeCount++;
            }

            return (double)decorativeCount / line.Length > 0.75;
        }

        private static int CountDots(string text)
        {
            int dots = 0;

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '.')
                    dots++;
            }

            return dots;
        }

        private static string SanitizeLine(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            string withoutAnsi = StripAnsiCodes(raw);
            var sb = new StringBuilder(withoutAnsi.Length);

            foreach (char c in withoutAnsi)
            {
                if (c == '\uFEFF' || c == '\0')
                    continue;

                if (char.IsControl(c) && c != '\t')
                    continue;

                sb.Append(c);
            }

            return sb.ToString().Trim();
        }

        private static string StripAnsiCodes(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('\x1B') < 0)
                return text ?? string.Empty;

            var sb = new StringBuilder(text.Length);

            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\x1B' &&
                    i + 1 < text.Length &&
                    text[i + 1] == '[')
                {
                    i += 2;

                    while (i < text.Length &&
                           !char.IsLetter(text[i]))
                    {
                        i++;
                    }

                    continue;
                }

                sb.Append(text[i]);
            }

            return sb.ToString();
        }

        #endregion

        #region State

        private void ResetStateLocked(bool clearRoot)
        {
            _generation++;

            if (clearRoot)
                _rootNormalized = null;

            _commitFilesProcessed = 0;
            _commitFilesTotal = 0;

            _commitAddedCount = 0;
            _commitDeletedCount = 0;
            _commitUpdatedCount = 0;
            _commitReplacedCount = 0;

            _transactionCandidates.Clear();
            _transactionCandidateTotalBytes = 0;

            _lastSendingFilePath = null;
            _lastSendingLetter = null;
            _lastSendingCount = 0;
            _lastSendingTotal = 0;

            _phase = CommitPhase.None;
            _seenCommitOutput = false;
            _transmittingPhaseLogged = false;
            _committingPhaseLogged = false;
            _transmittingDots = 0;

            _lastActionKey = null;
            _lastActionTick = 0;
            _lastErrorLine = null;
            _lastErrorTick = 0;
            _lastCommittedLine = null;
            _lastCommittedTick = 0;

            _lastSendingUiTick = 0;
            _lastTransmittingUiTick = 0;

            _lastProgressValue = 0f;
            _lastProgressPercent = -1;
        }

        private void StartNewTransactionLocked()
        {
            _transactionCandidates.Clear();
            _transactionCandidateTotalBytes = 0;
            _transmittingDots = 0;
            _transmittingPhaseLogged = false;
            _committingPhaseLogged = false;
        }

        private string BuildLiveStatsLineLocked()
        {
            var sb = new StringBuilder(96);

            if (_commitAddedCount > 0)
                sb.Append($"<color={SVNColors.StatusAdded}>A:{_commitAddedCount}</color>");

            if (_commitUpdatedCount > 0)
            {
                if (sb.Length > 0) sb.Append("  ");
                sb.Append($"<color={SVNColors.StatusModified}>M:{_commitUpdatedCount}</color>");
            }

            if (_commitDeletedCount > 0)
            {
                if (sb.Length > 0) sb.Append("  ");
                sb.Append($"<color={SVNColors.StatusDeleted}>D:{_commitDeletedCount}</color>");
            }

            if (_commitReplacedCount > 0)
            {
                if (sb.Length > 0) sb.Append("  ");
                sb.Append($"<color={SVNColors.StatusReplaced}>R:{_commitReplacedCount}</color>");
            }

            return sb.ToString();
        }

        #endregion

        #region UI

        private void UpdateProgressLocked(float value, bool force = false)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return;

            float clamped = Math.Max(0f, Math.Min(1f, value));

            if (clamped + 0.0001f < _lastProgressValue)
                return;

            int percent = (int)Math.Round(clamped * 100f);

            if (!force && percent == _lastProgressPercent)
                return;

            _lastProgressValue = Math.Max(_lastProgressValue, clamped);
            _lastProgressPercent = percent;

            int generation = _generation;
            float capturedValue = clamped;

            PostSafeLocked(() =>
            {
                if (generation != _generation)
                    return;

                try { _uiHelper?.UpdateProgress(capturedValue); }
                catch { }
            });
        }

        private void LogLocked(string message)
        {
            if (string.IsNullOrWhiteSpace(message) || _uiHelper == null)
                return;

            int generation = _generation;
            string capturedMessage = message;

            PostSafeLocked(() =>
            {
                if (generation != _generation)
                    return;

                try { _uiHelper.Log(capturedMessage); }
                catch { }
            });
        }

        private void PostCurrentFileTextLocked(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            int generation = _generation;
            string capturedMessage = message;

            PostSafeLocked(() =>
            {
                if (generation != _generation)
                    return;

                try
                {
                    if (_ui?.CommitCurrentFileText != null)
                        _ui.CommitCurrentFileText.text = capturedMessage;
                }
                catch
                {
                    // UI moglo zostac zniszczone miedzy kolejkowaniem
                    // a wykonaniem na main thread.
                }
            });
        }

        private void PostSafeLocked(Action action)
        {
            if (action == null || _uiHelper == null || IsInactiveSafe())
                return;

            try
            {
                _uiHelper.PostSafe(action);
            }
            catch
            {
                // Live output nie moze wywrocic procesu commita.
            }
        }

        private bool IsInactiveSafe()
        {
            try
            {
                return _isInactive();
            }
            catch
            {
                return true;
            }
        }

        private static string GetActionLetterHexSafe(string letter)
        {
            try
            {
                string hex = SVNColors.GetActionLetterHex(letter ?? "M");
                return string.IsNullOrWhiteSpace(hex)
                    ? SVNColors.Info
                    : hex;
            }
            catch
            {
                return SVNColors.Info;
            }
        }

        #endregion

        #region Paths

        private string GetRootLocked()
        {
            if (!string.IsNullOrWhiteSpace(_rootNormalized))
                return _rootNormalized;

            try
            {
                return NormalizeRootLocal(_manager?.WorkingDir);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void NormalizeDisplayPath(
            string root,
            string rawPath,
            out string displayPath,
            out string canonicalPath,
            out bool isInsideRoot)
        {
            displayPath = string.Empty;
            canonicalPath = null;
            isInsideRoot = false;

            if (string.IsNullOrWhiteSpace(rawPath))
                return;

            string path = StripSurroundingQuotes(rawPath.Trim())
                .Replace('\\', '/')
                .Trim();

            if (string.IsNullOrWhiteSpace(path))
                return;

            if (string.Equals(
                    path,
                    ".svn-root",
                    StringComparison.OrdinalIgnoreCase))
            {
                displayPath = ".";
                canonicalPath = ".";
                isInsideRoot = true;
                return;
            }

            if (path.StartsWith(
                    ".svn-root/",
                    StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(".svn-root/".Length);
            }

            if (Path.IsPathRooted(path))
            {
                string rootedPath = path;

                try
                {
                    rootedPath = Path.GetFullPath(
                            path.Replace('/', Path.DirectorySeparatorChar))
                        .Replace('\\', '/');
                }
                catch
                {
                    rootedPath = path;
                }

                string relative = string.IsNullOrWhiteSpace(root)
                    ? null
                    : MakeRelative(root, rootedPath);

                if (relative == null)
                {
                    displayPath = rootedPath;
                    return;
                }

                path = relative;

                if (string.IsNullOrWhiteSpace(path))
                {
                    displayPath = ".";
                    canonicalPath = ".";
                    isInsideRoot = true;
                    return;
                }
            }
            else if (IsDriveRelativePath(path))
            {
                displayPath = path;
                return;
            }

            var segments = new List<string>();

            foreach (string segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                    continue;

                if (segment == "..")
                {
                    if (segments.Count == 0)
                    {
                        displayPath = path;
                        return;
                    }

                    segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                segments.Add(segment);
            }

            canonicalPath = segments.Count == 0
                ? "."
                : string.Join("/", segments);

            if (string.Equals(
                    canonicalPath,
                    ".svn-root",
                    StringComparison.OrdinalIgnoreCase))
            {
                canonicalPath = ".";
            }

            displayPath = canonicalPath;
            isInsideRoot = true;
        }

        private static long TryGetFileSize(
            string root,
            string canonicalPath,
            out bool isRegularFile)
        {
            isRegularFile = false;

            if (string.IsNullOrWhiteSpace(root) ||
                string.IsNullOrWhiteSpace(canonicalPath) ||
                canonicalPath == ".")
            {
                return 0;
            }

            try
            {
                string native = ResolvePhysicalPath(root, canonicalPath);

                if (string.IsNullOrWhiteSpace(native) ||
                    !IsPhysicalPathInsideRoot(root, native) ||
                    !File.Exists(native))
                {
                    return 0;
                }

                isRegularFile = true;
                return Math.Max(0, new FileInfo(native).Length);
            }
            catch
            {
                isRegularFile = false;
                return 0;
            }
        }

        private static bool IsPhysicalPathInsideRoot(string root, string nativePath)
        {
            try
            {
                string rootNative = Path.GetFullPath(
                    root.Replace('/', Path.DirectorySeparatorChar));

                string pathNative = Path.GetFullPath(nativePath);

                if (string.Equals(
                        rootNative,
                        pathNative,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                string rootWithSeparator =
                    rootNative.TrimEnd(
                        Path.DirectorySeparatorChar,
                        Path.AltDirectorySeparatorChar) +
                    Path.DirectorySeparatorChar;

                return pathNative.StartsWith(
                    rootWithSeparator,
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeRootLocal(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return string.Empty;

            string normalized = root.Trim().Replace('\\', '/');

            if (normalized.Length == 2 &&
                char.IsLetter(normalized[0]) &&
                normalized[1] == ':')
            {
                return string.Empty;
            }

            try
            {
                normalized = Path.GetFullPath(
                        normalized.Replace('/', Path.DirectorySeparatorChar))
                    .Replace('\\', '/');
            }
            catch
            {
                // Zostaw forme tekstowa.
            }

            if (normalized.Length > 3)
                normalized = normalized.TrimEnd('/');

            return normalized;
        }

        private static bool IsDriveRelativePath(string path)
        {
            return path.Length >= 2 &&
                   char.IsLetter(path[0]) &&
                   path[1] == ':' &&
                   (path.Length == 2 || path[2] != '/');
        }

        private static string StripSurroundingQuotes(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2)
                return value ?? string.Empty;

            char first = value[0];
            char last = value[value.Length - 1];

            if ((first == '"' && last == '"') ||
                (first == '\'' && last == '\''))
            {
                return value.Substring(1, value.Length - 2).Trim();
            }

            return value;
        }

        #endregion

        #region Text Helpers

        private static string EscapeRichText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
                return text;

            var sb = new StringBuilder(text.Length + 32);

            foreach (char c in text)
            {
                if (c == '<')
                    sb.Append("<noparse><</noparse>");
                else if (c == '>')
                    sb.Append("<noparse>></noparse>");
                else
                    sb.Append(c);
            }

            return sb.ToString();
        }

        private static string TruncateMiddle(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
                return text ?? string.Empty;

            if (maxLength <= 3)
                return text.Substring(0, maxLength);

            int tailLength = (maxLength - 3) * 2 / 3;
            int headLength = maxLength - 3 - tailLength;

            return text.Substring(0, headLength) +
                   "..." +
                   text.Substring(text.Length - tailLength);
        }

        private static string TruncateEnd(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
                return text ?? string.Empty;

            if (maxLength <= 3)
                return text.Substring(0, maxLength);

            return text.Substring(0, maxLength - 3) + "...";
        }

        private enum CommitPhase
        {
            None,
            Sending,
            Transmitting,
            Committing,
            Committed
        }

        private sealed class SendingEntry
        {
            public string Path;
            public string Letter;
            public long Size;
            public int ActionIndex;
            public long CandidatePrefixBytes;
        }

        #endregion
    }
}