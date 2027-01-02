using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace SVN.Core
{
    public class SvnMergeSnapshotManager
    {
        private const string PrefMergeSource = "SVN_UndoMerge_Source";
        private const string PrefMergeRevBefore = "SVN_UndoMerge_RevBefore";
        private const string PrefMergeRevAfter = "SVN_UndoMerge_RevAfter";
        private const string PrefHasRollback = "SVN_UndoMerge_HasRollback";
        private const string PrefMergeTimestamp = "SVN_UndoMerge_Timestamp";

        private const string SnapshotFileName = "merge_snapshot.json";
        private const string TemporaryFileSuffix = ".tmp";
        private const string BackupFileSuffix = ".bak";
        private const string RestoreTemporaryFileSuffix = ".restore.tmp";
        private const long MaxSnapshotFileBytes = 1000000;

        private readonly Func<string> _getWcRoot;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarning;

        private static readonly object _fileLock = new object();

        private volatile SnapshotState _state;
        private SnapshotState _persistedState;
        private string _lastLoadedSnapshotKey;
        private string _lastKnownSnapshotPath;

        public string LastMergeSource => _state?.Source;
        public bool HasRollbackPoint => _state != null;
        public string LastMergeRevisionBefore => _state?.RevisionBefore;
        public string LastMergeRevisionAfter => _state?.RevisionAfter;
        public string LastMergeRevisionList => _state?.RevisionList;
        public string LastMergeWorkingCopyUrl => _state?.WorkingCopyUrl;
        public string LastMergeWorkingCopyRoot => _state?.WorkingCopyRoot;
        public string LastMergeRepositoryUuid => _state?.RepositoryUuid;
        public string LastMergeTimestamp => _state?.Timestamp;

        internal string CurrentSnapshotPath => _state?.Path;

        public SvnMergeSnapshotManager(
            Func<string> getWcRoot,
            Action<string> logInfo,
            Action<string> logWarning)
        {
            _getWcRoot = getWcRoot ?? (() => null);
            _logInfo = logInfo ?? (_ => { });
            _logWarning = logWarning ?? (_ => { });

            LoadRollbackSnapshot();
        }

        public void SetSnapshot(
            string source,
            string revBefore,
            string revAfter,
            string revisionList = null,
            string workingCopyUrl = null,
            string workingCopyRoot = null,
            string repositoryUuid = null)
        {
            var raw = new SnapshotData
            {
                Source = source,
                RevisionBefore = revBefore,
                RevisionAfter = revAfter,
                RevisionList = revisionList,
                WorkingCopyUrl = workingCopyUrl,
                WorkingCopyRoot = workingCopyRoot,
                RepositoryUuid = repositoryUuid
            };

            if (!TryNormalizeSnapshot(raw, out SnapshotData normalized, out string error))
                throw new ArgumentException("Invalid merge snapshot: " + error);

            lock (_fileLock)
            {
                string anchor = SafeGetWcRoot();
                string path = ResolveSnapshotFilePath(anchor, updateLastKnown: true);
                _state = SnapshotState.FromData(normalized, path, anchor);
            }
        }

        public bool SaveRollbackSnapshot()
        {
            lock (_fileLock)
            {
                SnapshotState state = _state;
                if (state == null)
                {
                    Warn("[Snapshot] Nothing to save: no rollback point is set.");
                    return false;
                }

                if (TrySaveRollbackSnapshot(state, out SnapshotState savedState))
                {
                    _persistedState = savedState;
                    if (ReferenceEquals(_state, state))
                        _state = savedState;
                    return true;
                }

                _state = _persistedState;
                return false;
            }
        }

        private bool TrySaveRollbackSnapshot(
            SnapshotState state,
            out SnapshotState savedState)
        {
            savedState = null;

            string path = state.Path;
            if (string.IsNullOrWhiteSpace(path) &&
                !string.IsNullOrWhiteSpace(state.Anchor))
            {
                path = ResolveSnapshotFilePath(state.Anchor, updateLastKnown: false);
            }
            if (string.IsNullOrWhiteSpace(path) &&
                string.IsNullOrWhiteSpace(state.Anchor))
            {
                path = GetSnapshotFilePath();
            }

            if (string.IsNullOrWhiteSpace(path))
            {
                Warn("[Snapshot] Save failed: could not resolve .svn directory for the snapshot working copy.");
                return false;
            }

            string temporaryPath = path + TemporaryFileSuffix;
            string backupPath = path + BackupFileSuffix;

            var data = new SnapshotData
            {
                Source = state.Source,
                RevisionBefore = state.RevisionBefore,
                RevisionAfter = state.RevisionAfter,
                RevisionList = state.RevisionList,
                WorkingCopyUrl = state.WorkingCopyUrl,
                WorkingCopyRoot = state.WorkingCopyRoot,
                RepositoryUuid = state.RepositoryUuid,
                Timestamp = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
            };

            if (!TryNormalizeSnapshot(data, out SnapshotData normalized, out string error))
            {
                Warn("[Snapshot] Refusing to save an incomplete snapshot: " + error);
                return false;
            }

            data = normalized;
            bool hadExistingMain = File.Exists(path);
            bool mainTouched = false;

            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                string json = JsonUtility.ToJson(data, true);
                WriteAndFlush(temporaryPath, new UTF8Encoding(false).GetBytes(json));

                if (!TryReadSnapshot(temporaryPath, out SnapshotData temporaryData) ||
                    !SnapshotMatches(temporaryData, data))
                {
                    throw new IOException("Temporary snapshot failed verification.");
                }

                mainTouched = true;

                if (hadExistingMain)
                    ReplaceSnapshotFile(temporaryPath, path, backupPath, data);
                else
                    File.Move(temporaryPath, path);

                if (!TryReadSnapshot(path, out SnapshotData savedData) ||
                    !SnapshotMatches(savedData, data))
                {
                    throw new IOException("Saved snapshot failed verification.");
                }

                TryDeleteFile(temporaryPath);
                savedState = state.WithPathAndTimestamp(path, data.Timestamp);
                _lastKnownSnapshotPath = path;

                Info(
                    "[Snapshot] Saved and verified -> " + state.Source +
                    " | r" + state.RevisionBefore +
                    " -> r" + state.RevisionAfter);
                return true;
            }
            catch (Exception ex)
            {
                TryDeleteFile(temporaryPath);

                if (mainTouched)
                    TryRollbackMainAfterFailedSave(path, backupPath, data, hadExistingMain);

                Warn(
                    "[Snapshot] Save failed. Recovery files were preserved where possible: " +
                    ex.Message);
                return false;
            }
        }

        private void TryRollbackMainAfterFailedSave(
            string path,
            string backupPath,
            SnapshotData attemptedData,
            bool hadExistingMain)
        {
            try
            {
                if (TryReadSnapshot(path, out SnapshotData mainData) &&
                    SnapshotMatches(mainData, attemptedData))
                {
                    return;
                }

                if (TryReadSnapshot(backupPath, out SnapshotData backupData))
                {
                    if (RestoreCandidateToMain(backupPath, path, backupData))
                    {
                        Warn("[Snapshot] Restored previous snapshot after failed save.");
                        return;
                    }
                }

                if (!hadExistingMain)
                    TryDeleteFile(path);
            }
            catch (Exception ex)
            {
                Warn("[Snapshot] Could not roll back main snapshot file: " + ex.Message);
            }
        }

        private static void WriteAndFlush(string path, byte[] bytes)
        {
            using (var stream = new FileStream(
                       path,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                try
                {
                    stream.Flush(true);
                }
                catch (PlatformNotSupportedException)
                {
                    stream.Flush();
                }
                catch (NotSupportedException)
                {
                    stream.Flush();
                }
            }
        }

        private void ReplaceSnapshotFile(
            string temporaryPath,
            string path,
            string backupPath,
            SnapshotData expectedData)
        {
            try
            {
                ClearReadOnlyIfNeeded(path);
                File.Replace(temporaryPath, path, backupPath);
            }
            catch (Exception ex) when (
                ex is PlatformNotSupportedException ||
                ex is NotSupportedException ||
                ex is IOException ||
                ex is UnauthorizedAccessException)
            {
                Warn("[Snapshot] File.Replace failed; using fallback: " + ex.Message);
                ReplaceWithFallback(temporaryPath, path, backupPath, expectedData);
            }
        }

        private void ReplaceWithFallback(
            string temporaryPath,
            string path,
            string backupPath,
            SnapshotData expectedData)
        {
            bool movedOriginalToBackup = false;

            if (File.Exists(path))
            {
                bool mainIsValid = TryReadSnapshot(path, out _);
                bool backupIsValid = TryReadSnapshot(backupPath, out _);

                if (mainIsValid)
                {
                    TryDeleteFile(backupPath);
                    ClearReadOnlyIfNeeded(path);
                    File.Move(path, backupPath);
                    movedOriginalToBackup = true;
                }
                else
                {
                    if (!backupIsValid)
                        TryDeleteFile(backupPath);
                    TryDeleteFile(path);
                }
            }

            try
            {
                File.Move(temporaryPath, path);

                if (!TryReadSnapshot(path, out SnapshotData replacedData) ||
                    !SnapshotMatches(replacedData, expectedData))
                {
                    throw new IOException("Replacement snapshot failed verification.");
                }
            }
            catch
            {
                if (movedOriginalToBackup && File.Exists(backupPath))
                {
                    bool mainIsUsable =
                        TryReadSnapshot(path, out SnapshotData mainData) &&
                        SnapshotMatches(mainData, expectedData);

                    if (!mainIsUsable)
                    {
                        try
                        {
                            TryDeleteFile(path);
                            File.Move(backupPath, path);
                        }
                        catch (Exception restoreException)
                        {
                            Warn(
                                "[Snapshot] Could not restore main file. Backup remains at '" +
                                backupPath + "': " + restoreException.Message);
                        }
                    }
                }

                throw;
            }
        }

        public void ClearRollbackSnapshot(bool deleteDisk = true)
        {
            lock (_fileLock)
            {
                SnapshotState state = _state;
                SnapshotState persisted = _persistedState;
                bool hadRollback = state != null || persisted != null;
                string lastKnownPath = _lastKnownSnapshotPath;

                var knownPaths = new List<string>();
                if (!string.IsNullOrWhiteSpace(state?.Path))
                    knownPaths.Add(state.Path);
                if (!string.IsNullOrWhiteSpace(persisted?.Path) &&
                    !knownPaths.Contains(persisted.Path, StringComparer.OrdinalIgnoreCase))
                {
                    knownPaths.Add(persisted.Path);
                }

                ClearMemoryOnlyLocked();

                if (!deleteDisk)
                    return;

                if (knownPaths.Count == 0)
                {
                    string fallback = GetSnapshotFilePath() ?? lastKnownPath;
                    if (!string.IsNullOrWhiteSpace(fallback))
                        knownPaths.Add(fallback);
                }

                bool allFilesRemoved = true;
                if (knownPaths.Count == 0)
                {
                    allFilesRemoved = !hadRollback;
                }
                else
                {
                    foreach (string path in knownPaths)
                    {
                        allFilesRemoved &= TryDeleteFile(path);
                        allFilesRemoved &= TryDeleteFile(path + TemporaryFileSuffix);
                        allFilesRemoved &= TryDeleteFile(path + BackupFileSuffix);
                        allFilesRemoved &= TryDeleteFile(path + RestoreTemporaryFileSuffix);
                    }
                }

                try
                {
                    DeleteLegacyPlayerPrefs();
                }
                catch (Exception ex)
                {
                    allFilesRemoved = false;
                    Warn("[Snapshot] Could not clear legacy PlayerPrefs: " + ex.Message);
                }

                if (!allFilesRemoved)
                    Warn("[Snapshot] Cleared from memory, but disk cleanup was incomplete.");
            }
        }

        public void ClearRollbackSnapshotForCurrentWorkingCopy()
        {
            lock (_fileLock)
            {
                string path = GetSnapshotFilePath();
                ClearMemoryOnlyLocked();

                if (string.IsNullOrWhiteSpace(path))
                {
                    Warn("[Snapshot] Could not resolve current working copy snapshot path.");
                    return;
                }

                bool removed = true;
                removed &= TryDeleteFile(path);
                removed &= TryDeleteFile(path + TemporaryFileSuffix);
                removed &= TryDeleteFile(path + BackupFileSuffix);
                removed &= TryDeleteFile(path + RestoreTemporaryFileSuffix);

                try
                {
                    DeleteLegacyPlayerPrefs();
                }
                catch (Exception ex)
                {
                    removed = false;
                    Warn("[Snapshot] Could not clear legacy PlayerPrefs: " + ex.Message);
                }

                if (!removed)
                    Warn("[Snapshot] Current WC snapshot cleanup was incomplete.");
            }
        }

        private void ClearMemoryOnlyLocked()
        {
            _state = null;
            _persistedState = null;
            _lastLoadedSnapshotKey = null;
            _lastKnownSnapshotPath = null;
        }

        public void LoadRollbackSnapshot()
        {
            lock (_fileLock)
            {
                LoadFromFile();
                if (HasRollbackPoint)
                    return;

                string path = GetSnapshotFilePath();
                if (!string.IsNullOrWhiteSpace(path) && !HasAnySnapshotFile(path))
                    MigrateFromLegacyPlayerPrefs();
            }
        }

        private static bool HasAnySnapshotFile(string path)
        {
            return File.Exists(path) ||
                   File.Exists(path + TemporaryFileSuffix) ||
                   File.Exists(path + BackupFileSuffix) ||
                   File.Exists(path + RestoreTemporaryFileSuffix);
        }

        private void MigrateFromLegacyPlayerPrefs()
        {
            try
            {
                if (PlayerPrefs.GetInt(PrefHasRollback, 0) != 1)
                    return;

                var raw = new SnapshotData
                {
                    Source = PlayerPrefs.GetString(PrefMergeSource, string.Empty),
                    RevisionBefore = PlayerPrefs.GetString(PrefMergeRevBefore, string.Empty),
                    RevisionAfter = PlayerPrefs.GetString(PrefMergeRevAfter, string.Empty)
                };

                if (!TryNormalizeSnapshot(raw, out SnapshotData normalized, out _))
                {
                    Warn(
                        "[Snapshot] Legacy PlayerPrefs snapshot is incomplete. " +
                        "Legacy values were kept for recovery.");
                    return;
                }

                SetSnapshot(
                    normalized.Source,
                    normalized.RevisionBefore,
                    normalized.RevisionAfter);

                string timestamp = PlayerPrefs.GetString(PrefMergeTimestamp, "unknown");
                Info(
                    "[Snapshot] Migrating legacy PlayerPrefs snapshot -> " +
                    normalized.Source + " | r" + normalized.RevisionBefore +
                    " -> r" + normalized.RevisionAfter +
                    " | Timestamp: " + timestamp);

                if (!SaveRollbackSnapshot())
                {
                    Warn(
                        "[Snapshot] Migration failed. Legacy PlayerPrefs values were preserved.");
                    return;
                }

                try
                {
                    DeleteLegacyPlayerPrefs();
                }
                catch (Exception ex)
                {
                    Warn(
                        "[Snapshot] Migrated snapshot was saved, but legacy " +
                        "PlayerPrefs could not be cleared: " + ex.Message);
                    return;
                }

                Info("[Snapshot] Legacy PlayerPrefs migration completed.");
            }
            catch (Exception ex)
            {
                Warn("[Snapshot] PlayerPrefs migration failed: " + ex.Message);
            }
        }

        private static void DeleteLegacyPlayerPrefs()
        {
            PlayerPrefs.DeleteKey(PrefMergeSource);
            PlayerPrefs.DeleteKey(PrefMergeRevBefore);
            PlayerPrefs.DeleteKey(PrefMergeRevAfter);
            PlayerPrefs.DeleteKey(PrefHasRollback);
            PlayerPrefs.DeleteKey(PrefMergeTimestamp);
            PlayerPrefs.Save();
        }

        public void LoadFromFile()
        {
            lock (_fileLock)
            {
                string anchor = SafeGetWcRoot();
                string path = ResolveSnapshotFilePath(anchor, updateLastKnown: true);

                if (string.IsNullOrWhiteSpace(path))
                {
                    ClearMemoryOnlyLocked();
                    return;
                }

                SnapshotData data = null;
                string loadedPath = null;

                if (TryReadSnapshot(path, out data))
                {
                    loadedPath = path;
                }
                else if (TryReadSnapshot(path + BackupFileSuffix, out data))
                {
                    loadedPath = path + BackupFileSuffix;
                }
                else if (TryReadSnapshot(path + TemporaryFileSuffix, out data))
                {
                    loadedPath = path + TemporaryFileSuffix;
                }

                if (data == null || loadedPath == null)
                {
                    ClearMemoryOnlyLocked();

                    if (HasAnySnapshotFile(path))
                    {
                        Warn(
                            "[Snapshot] Snapshot files exist but none is valid; " +
                            "they were preserved for recovery.");
                    }
                    return;
                }

                if (!string.Equals(loadedPath, path, StringComparison.OrdinalIgnoreCase))
                    TryRestoreCandidate(loadedPath, path, data);

                var state = SnapshotState.FromData(data, path, anchor);
                _state = state;
                _persistedState = state;
                _lastKnownSnapshotPath = path;

                string snapshotKey =
                    path + "|" + data.Source + "|" +
                    data.RevisionBefore + "|" + data.RevisionAfter + "|" +
                    (data.RevisionList ?? string.Empty) + "|" +
                    (data.WorkingCopyUrl ?? string.Empty) + "|" +
                    (data.Timestamp ?? string.Empty);

                if (!string.Equals(
                        _lastLoadedSnapshotKey,
                        snapshotKey,
                        StringComparison.Ordinal))
                {
                    _lastLoadedSnapshotKey = snapshotKey;
                    Info(
                        "[Snapshot] Loaded: " + data.Source +
                        " | r" + data.RevisionBefore +
                        " -> r" + data.RevisionAfter);
                }
            }
        }

        private void TryRestoreCandidate(
            string candidatePath,
            string mainPath,
            SnapshotData expectedData)
        {
            try
            {
                if (RestoreCandidateToMain(candidatePath, mainPath, expectedData))
                {
                    Info("[Snapshot] Recovered main snapshot from '" + candidatePath + "'.");
                }
                else
                {
                    Warn(
                        "[Snapshot] Snapshot is readable at '" + candidatePath +
                        "', but could not be restored as the main file.");
                }
            }
            catch (Exception ex)
            {
                Warn(
                    "[Snapshot] Snapshot is readable at '" + candidatePath +
                    "', but could not be restored as the main file: " + ex.Message);
            }
        }

        private bool RestoreCandidateToMain(
            string candidatePath,
            string mainPath,
            SnapshotData expectedData)
        {
            if (string.IsNullOrWhiteSpace(candidatePath) ||
                string.IsNullOrWhiteSpace(mainPath) ||
                !File.Exists(candidatePath))
            {
                return false;
            }

            if (string.Equals(candidatePath, mainPath, StringComparison.OrdinalIgnoreCase))
                return TryReadSnapshot(mainPath, out _);

            string temporaryPath = mainPath + TemporaryFileSuffix;

            if (string.Equals(candidatePath, temporaryPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadSnapshot(candidatePath, out SnapshotData tmpData) ||
                    (expectedData != null && !SnapshotMatches(tmpData, expectedData)))
                {
                    return false;
                }

                TryDeleteFile(mainPath);
                File.Move(candidatePath, mainPath);

                return TryReadSnapshot(mainPath, out SnapshotData restoredTmp) &&
                       (expectedData == null || SnapshotMatches(restoredTmp, expectedData));
            }

            string restoreTempPath = mainPath + RestoreTemporaryFileSuffix;
            File.Copy(candidatePath, restoreTempPath, true);

            if (!TryReadSnapshot(restoreTempPath, out SnapshotData copiedData) ||
                (expectedData != null && !SnapshotMatches(copiedData, expectedData)))
            {
                TryDeleteFile(restoreTempPath);
                return false;
            }

            TryDeleteFile(mainPath);
            File.Move(restoreTempPath, mainPath);

            return TryReadSnapshot(mainPath, out SnapshotData restoredData) &&
                   (expectedData == null || SnapshotMatches(restoredData, expectedData));
        }

        private static bool SnapshotMatches(SnapshotData left, SnapshotData right)
        {
            return left != null &&
                   right != null &&
                   string.Equals(left.Source, right.Source, StringComparison.Ordinal) &&
                   string.Equals(left.RevisionBefore, right.RevisionBefore, StringComparison.Ordinal) &&
                   string.Equals(left.RevisionAfter, right.RevisionAfter, StringComparison.Ordinal) &&
                   string.Equals(left.RevisionList, right.RevisionList, StringComparison.Ordinal) &&
                   string.Equals(left.WorkingCopyUrl, right.WorkingCopyUrl, StringComparison.Ordinal) &&
                   string.Equals(left.WorkingCopyRoot, right.WorkingCopyRoot, StringComparison.Ordinal) &&
                   string.Equals(left.RepositoryUuid, right.RepositoryUuid, StringComparison.Ordinal);
        }

        private static bool TryNormalizeSnapshot(
            SnapshotData raw,
            out SnapshotData normalized,
            out string error)
        {
            normalized = null;
            error = string.Empty;

            if (raw == null)
            {
                error = "snapshot data is missing.";
                return false;
            }

            string source = NormalizeUrl(raw.Source);
            if (source == null)
            {
                error = "merge source is empty or contains whitespace/control characters.";
                return false;
            }

            if (!TryParseRevisionNumber(raw.RevisionBefore, out long before) ||
                !TryParseRevisionNumber(raw.RevisionAfter, out long after) ||
                after <= before)
            {
                error = "revision range is invalid.";
                return false;
            }

            if (!TryNormalizeRevisionList(
                    raw.RevisionList,
                    before,
                    after,
                    out string revisionList))
            {
                error =
                    "revision list is invalid, too large, or outside the snapshot range.";
                return false;
            }

            string workingCopyUrl = null;
            if (!string.IsNullOrWhiteSpace(raw.WorkingCopyUrl))
            {
                workingCopyUrl = NormalizeUrl(raw.WorkingCopyUrl);
                if (workingCopyUrl == null)
                {
                    error = "working copy URL contains whitespace/control characters.";
                    return false;
                }
            }

            string workingCopyRoot = null;
            if (!string.IsNullOrWhiteSpace(raw.WorkingCopyRoot))
            {
                workingCopyRoot = NormalizePath(raw.WorkingCopyRoot);
                if (workingCopyRoot == null)
                {
                    error = "working copy root contains control characters.";
                    return false;
                }
            }

            string repositoryUuid = null;
            if (!string.IsNullOrWhiteSpace(raw.RepositoryUuid))
            {
                repositoryUuid = raw.RepositoryUuid.Trim();
                if (repositoryUuid.Any(c =>
                        char.IsControl(c) || char.IsWhiteSpace(c) ||
                        c == '"' || c == '\''))
                {
                    error = "repository UUID is invalid.";
                    return false;
                }
            }

            string timestamp = null;
            if (!string.IsNullOrWhiteSpace(raw.Timestamp) &&
                DateTime.TryParse(
                    raw.Timestamp.Trim(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out DateTime parsedTimestamp))
            {
                timestamp = parsedTimestamp
                    .ToUniversalTime()
                    .ToString("o", CultureInfo.InvariantCulture);
            }

            normalized = new SnapshotData
            {
                Source = source,
                RevisionBefore = before.ToString(CultureInfo.InvariantCulture),
                RevisionAfter = after.ToString(CultureInfo.InvariantCulture),
                RevisionList = revisionList,
                WorkingCopyUrl = workingCopyUrl,
                WorkingCopyRoot = workingCopyRoot,
                RepositoryUuid = repositoryUuid,
                Timestamp = timestamp
            };

            return true;
        }

        private static string NormalizeUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string trimmed = value.Trim();
            if (trimmed.StartsWith("-", StringComparison.Ordinal) ||
                trimmed.Any(c =>
                    char.IsControl(c) ||
                    char.IsWhiteSpace(c) ||
                    c == '"' ||
                    c == '\''))
            {
                return null;
            }

            while (trimmed.Length > 1 && trimmed.EndsWith("/", StringComparison.Ordinal))
            {
                if (trimmed.EndsWith("://", StringComparison.Ordinal))
                    break;
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed.Length == 0 ? null : trimmed;
        }

        private static string NormalizePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            string trimmed = value.Trim();
            return trimmed.Any(char.IsControl) ? null : trimmed;
        }

        private static bool TryParseRevisionNumber(string raw, out long revision)
        {
            revision = 0;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string value = raw.Trim();
            if (value.Length == 0 || value.Any(c => c < '0' || c > '9'))
                return false;

            return long.TryParse(
                       value,
                       NumberStyles.None,
                       CultureInfo.InvariantCulture,
                       out revision) &&
                   revision >= 0;
        }

        private static bool TryNormalizeRevisionList(
            string revisionList,
            long before,
            long after,
            out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(revisionList))
                return true;

            string[] parts = revisionList.Split(
                new[] { ',', ';', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0 ||
                parts.Length > SvnMergeLimits.MaxUndoListRevisions)
            {
                return false;
            }

            var revisions = new List<long>();

            foreach (string part in parts)
            {
                int separatorIndex = part.IndexOf('-');
                if (separatorIndex < 0)
                    separatorIndex = part.IndexOf(':');

                if (separatorIndex > 0)
                {
                    string startText = part.Substring(0, separatorIndex);
                    string endText = part.Substring(separatorIndex + 1);

                    if (!TryParseRevisionNumber(startText, out long start) ||
                        !TryParseRevisionNumber(endText, out long end) ||
                        end < start ||
                        start <= before ||
                        end > after)
                    {
                        return false;
                    }

                    long count = end - start + 1;
                    if (count > SvnMergeLimits.MaxUndoListRevisions ||
                        revisions.Count + count > SvnMergeLimits.MaxUndoListRevisions)
                    {
                        return false;
                    }

                    for (long revision = start; revision <= end; revision++)
                        revisions.Add(revision);
                }
                else
                {
                    if (!TryParseRevisionNumber(part, out long revision) ||
                        revision <= before ||
                        revision > after)
                    {
                        return false;
                    }

                    revisions.Add(revision);
                    if (revisions.Count > SvnMergeLimits.MaxUndoListRevisions)
                        return false;
                }
            }

            List<long> distinct = revisions
                .Distinct()
                .OrderBy(revision => revision)
                .ToList();

            if (distinct.Count == 0)
                return false;

            normalized = string.Join(
                ",",
                distinct.Select(r => r.ToString(CultureInfo.InvariantCulture)));
            return true;
        }

        private bool TryReadSnapshot(string path, out SnapshotData data)
        {
            data = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            try
            {
                byte[] bytes;
                using (var stream = new FileStream(
                           path,
                           FileMode.Open,
                           FileAccess.Read,
                           FileShare.ReadWrite | FileShare.Delete))
                {
                    if (stream.Length == 0 || stream.Length > MaxSnapshotFileBytes)
                        return false;

                    bytes = new byte[(int)stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read <= 0)
                            return false;
                        offset += read;
                    }

                    if (stream.ReadByte() != -1)
                        return false;
                }

                string json = new UTF8Encoding(false, true).GetString(bytes);
                if (string.IsNullOrWhiteSpace(json))
                    return false;

                SnapshotData candidate = JsonUtility.FromJson<SnapshotData>(json);
                if (!TryNormalizeSnapshot(candidate, out SnapshotData normalized, out _))
                    return false;

                data = normalized;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private string SafeGetWcRoot()
        {
            try
            {
                return _getWcRoot?.Invoke();
            }
            catch (Exception ex)
            {
                Warn("[Snapshot] Could not get working copy root: " + ex.Message);
                return null;
            }
        }

        private string GetSnapshotFilePath()
        {
            return ResolveSnapshotFilePath(SafeGetWcRoot(), updateLastKnown: true);
        }

        private string ResolveSnapshotFilePath(string anchor, bool updateLastKnown)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(anchor))
                    return null;

                string current = Path.GetFullPath(anchor.Trim());
                if (File.Exists(current))
                    current = Path.GetDirectoryName(current);

                while (!string.IsNullOrWhiteSpace(current))
                {
                    string svnDirectory = Path.Combine(current, ".svn");
                    if (Directory.Exists(svnDirectory))
                    {
                        string path = Path.Combine(svnDirectory, SnapshotFileName);
                        if (updateLastKnown)
                            _lastKnownSnapshotPath = path;
                        return path;
                    }

                    DirectoryInfo parent = Directory.GetParent(current);
                    if (parent == null)
                        break;
                    current = parent.FullName;
                }

                return null;
            }
            catch (Exception ex)
            {
                Warn("[Snapshot] Could not resolve snapshot path: " + ex.Message);
                return null;
            }
        }

        private bool TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    ClearReadOnlyIfNeeded(path);
                    File.Delete(path);
                }
                return !File.Exists(path);
            }
            catch (Exception ex)
            {
                Warn("[Snapshot] Could not delete '" + path + "': " + ex.Message);
                return false;
            }
        }

        private static void ClearReadOnlyIfNeeded(string path)
        {
            if (!File.Exists(path))
                return;

            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }

        private void Info(string message)
        {
            try { _logInfo?.Invoke(message); }
            catch { }
        }

        private void Warn(string message)
        {
            try { _logWarning?.Invoke(message); }
            catch { }
        }

        private sealed class SnapshotState
        {
            internal readonly string Source;
            internal readonly string RevisionBefore;
            internal readonly string RevisionAfter;
            internal readonly string RevisionList;
            internal readonly string WorkingCopyUrl;
            internal readonly string WorkingCopyRoot;
            internal readonly string RepositoryUuid;
            internal readonly string Timestamp;
            internal readonly string Path;
            internal readonly string Anchor;

            private SnapshotState(
                string source,
                string revisionBefore,
                string revisionAfter,
                string revisionList,
                string workingCopyUrl,
                string workingCopyRoot,
                string repositoryUuid,
                string timestamp,
                string path,
                string anchor)
            {
                Source = source;
                RevisionBefore = revisionBefore;
                RevisionAfter = revisionAfter;
                RevisionList = revisionList;
                WorkingCopyUrl = workingCopyUrl;
                WorkingCopyRoot = workingCopyRoot;
                RepositoryUuid = repositoryUuid;
                Timestamp = timestamp;
                Path = path;
                Anchor = anchor;
            }

            internal static SnapshotState FromData(
                SnapshotData data,
                string path,
                string anchor)
            {
                return new SnapshotState(
                    data.Source,
                    data.RevisionBefore,
                    data.RevisionAfter,
                    data.RevisionList,
                    data.WorkingCopyUrl,
                    data.WorkingCopyRoot,
                    data.RepositoryUuid,
                    data.Timestamp,
                    path,
                    anchor);
            }

            internal SnapshotState WithPathAndTimestamp(string path, string timestamp)
            {
                return new SnapshotState(
                    Source,
                    RevisionBefore,
                    RevisionAfter,
                    RevisionList,
                    WorkingCopyUrl,
                    WorkingCopyRoot,
                    RepositoryUuid,
                    timestamp,
                    path,
                    Anchor);
            }
        }

        [Serializable]
        private class SnapshotData
        {
            public string Source;
            public string RevisionBefore;
            public string RevisionAfter;
            public string RevisionList;
            public string WorkingCopyUrl;
            public string WorkingCopyRoot;
            public string RepositoryUuid;
            public string Timestamp;
        }
    }
}
