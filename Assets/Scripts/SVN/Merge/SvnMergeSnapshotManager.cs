using System;
using System.Collections.Generic;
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

        // A valid snapshot is a few KB even with 1000 revisions.
        private const long MaxSnapshotFileBytes = 1000000;

        private readonly Func<string> _getWcRoot;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarning;

        private static readonly object _fileLock = new object();

        // Immutable snapshot state swapped as one reference, so compound
        // reads (source + revisions + list + branch) can never mix two
        // different snapshots.
        private volatile SnapshotState _state;

        // Last state known to be persisted on disk. A failed save reverts
        // memory to this state instead of pretending the new snapshot exists.
        private SnapshotState _persistedState;

        private string _lastLoadedSnapshotKey;
        private string _lastKnownSnapshotPath;

        public string LastMergeSource => _state?.Source;
        public bool HasRollbackPoint => _state != null;
        public string LastMergeRevisionBefore => _state?.RevisionBefore;
        public string LastMergeRevisionAfter => _state?.RevisionAfter;
        public string LastMergeRevisionList => _state?.RevisionList;
        public string LastMergeWorkingCopyUrl => _state?.WorkingCopyUrl;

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
            string workingCopyUrl = null)
        {
            var raw = new SnapshotData
            {
                Source = source,
                RevisionBefore = revBefore,
                RevisionAfter = revAfter,
                RevisionList = revisionList,
                WorkingCopyUrl = workingCopyUrl
            };

            // Validate and normalize BEFORE touching memory. Previously any
            // non-empty strings set HasRollbackPoint=true and only Save
            // discovered the snapshot was garbage.
            if (!TryNormalizeSnapshot(raw, out SnapshotData normalized, out string error))
                throw new ArgumentException("Invalid merge snapshot: " + error);

            lock (_fileLock)
            {
                // Remember which WC this snapshot belongs to. Save/Clear must
                // not silently retarget it to whatever WC is current later.
                string path = GetSnapshotFilePath();
                _state = SnapshotState.FromData(normalized, path);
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

                // Transactional memory: a failed save does not leave an
                // unsaved snapshot visible as a rollback point.
                _state = _persistedState;
                return false;
            }
        }

        private bool TrySaveRollbackSnapshot(
            SnapshotState state,
            out SnapshotState savedState)
        {
            savedState = null;

            string path = state.Path ?? GetSnapshotFilePath();

            if (string.IsNullOrWhiteSpace(path))
            {
                Warn("[Snapshot] Save failed: could not resolve .svn directory for current working copy.");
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
                Timestamp = DateTime.UtcNow.ToString("o")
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

                savedState = state.WithPath(path);
                _lastKnownSnapshotPath = path;

                Info(
                    $"[Snapshot] Saved and verified -> {state.Source} | " +
                    $"r{state.RevisionBefore} -> r{state.RevisionAfter}");

                return true;
            }
            catch (Exception ex)
            {
                TryDeleteFile(temporaryPath);

                if (mainTouched)
                    TryRollbackMainAfterFailedSave(path, backupPath, data, hadExistingMain);

                Warn(
                    $"[Snapshot] Save failed. Recovery files were preserved where possible: {ex.Message}");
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
                // Main already contains exactly what we tried to save:
                // the failure was elsewhere, keep it.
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
                {
                    // We created the main file and it failed verification.
                    TryDeleteFile(path);
                }

                // Otherwise leave main/backup untouched for manual recovery
                // or LoadFromFile candidate recovery.
            }
            catch (Exception ex)
            {
                Warn($"[Snapshot] Could not roll back main snapshot file: {ex.Message}");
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
                File.Replace(temporaryPath, path, backupPath);
            }
            catch (PlatformNotSupportedException ex)
            {
                Warn($"[Snapshot] File.Replace is unsupported; using fallback: {ex.Message}");
                ReplaceWithFallback(temporaryPath, path, backupPath, expectedData);
            }
            catch (NotSupportedException ex)
            {
                Warn($"[Snapshot] File.Replace is unsupported; using fallback: {ex.Message}");
                ReplaceWithFallback(temporaryPath, path, backupPath, expectedData);
            }
            catch (IOException ex)
            {
                // File.Replace may have failed because the destination was
                // locked/read-only; the fallback can still fail, but it
                // preserves the old main file as backup first.
                Warn($"[Snapshot] File.Replace failed; using fallback: {ex.Message}");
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
                                $"[Snapshot] Could not restore main file. " +
                                $"Backup remains available at '{backupPath}': {restoreException.Message}");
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
                bool hadRollback = state != null || _persistedState != null;
                string statePath = state?.Path ?? _persistedState?.Path;
                string lastKnownPath = _lastKnownSnapshotPath;

                ClearMemoryOnlyLocked();

                if (!deleteDisk)
                {
                    // Memory only (project change), no console log and no
                    // disk deletion in either the old or the new WC.
                    return;
                }

                // Delete the snapshot's own file first. Only fall back to
                // the current WC when there is no known snapshot path
                // (executor clearing a not-yet-loaded disk snapshot).
                string path = statePath ?? GetSnapshotFilePath() ?? lastKnownPath;
                bool allFilesRemoved = true;

                if (string.IsNullOrWhiteSpace(path))
                {
                    allFilesRemoved = !hadRollback;
                }
                else
                {
                    allFilesRemoved &= TryDeleteFile(path);
                    allFilesRemoved &= TryDeleteFile(path + TemporaryFileSuffix);
                    allFilesRemoved &= TryDeleteFile(path + BackupFileSuffix);
                    allFilesRemoved &= TryDeleteFile(path + RestoreTemporaryFileSuffix);

                    if (allFilesRemoved &&
                        string.Equals(path, _lastKnownSnapshotPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastKnownSnapshotPath = null;
                    }
                }

                try
                {
                    DeleteLegacyPlayerPrefs();
                }
                catch (Exception ex)
                {
                    allFilesRemoved = false;
                    Warn($"[Snapshot] Could not clear legacy PlayerPrefs: {ex.Message}");
                }

                if (!allFilesRemoved)
                    Warn("[Snapshot] Cleared from memory, but disk cleanup was incomplete.");
            }
        }

        private void ClearMemoryOnly()
        {
            lock (_fileLock)
            {
                ClearMemoryOnlyLocked();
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

                // Legacy PlayerPrefs nie maja informacji o projekcie.
                // Migrujemy tylko, gdy znamy aktualne WC i nie ma tam
                // zadnego pliku snapshotu ani plikow recovery.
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

                string source = PlayerPrefs.GetString(PrefMergeSource, string.Empty);
                string revisionBefore = PlayerPrefs.GetString(PrefMergeRevBefore, string.Empty);
                string revisionAfter = PlayerPrefs.GetString(PrefMergeRevAfter, string.Empty);

                var raw = new SnapshotData
                {
                    Source = source,
                    RevisionBefore = revisionBefore,
                    RevisionAfter = revisionAfter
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
                    $"[Snapshot] Migrating legacy PlayerPrefs snapshot -> {normalized.Source} | " +
                    $"r{normalized.RevisionBefore} -> r{normalized.RevisionAfter} | Timestamp: {timestamp}");

                if (!SaveRollbackSnapshot())
                {
                    // Save already reverted memory to the persisted state.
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
                        $"PlayerPrefs could not be cleared: {ex.Message}");
                    return;
                }

                Info("[Snapshot] Legacy PlayerPrefs migration completed.");
            }
            catch (Exception ex)
            {
                Warn($"[Snapshot] PlayerPrefs migration failed: {ex.Message}");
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
                string path = GetSnapshotFilePath();

                if (string.IsNullOrWhiteSpace(path))
                {
                    // Nie znamy aktualnego WC, wiec snapshot z pamieci
                    // moglby nalezec do poprzedniego projektu.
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
                    // Brak snapshotu w tym WC: nie zostawiaj snapshotu
                    // z poprzedniego projektu w pamieci.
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

                var state = SnapshotState.FromData(data, path);
                _state = state;
                _persistedState = state;
                _lastKnownSnapshotPath = path;

                string snapshotKey =
                    path + "|" + data.Source + "|" +
                    data.RevisionBefore + "|" + data.RevisionAfter + "|" +
                    (data.RevisionList ?? string.Empty) + "|" +
                    (data.Timestamp ?? string.Empty);

                if (!string.Equals(
                        _lastLoadedSnapshotKey,
                        snapshotKey,
                        StringComparison.Ordinal))
                {
                    _lastLoadedSnapshotKey = snapshotKey;
                    Info(
                        $"[Snapshot] Loaded: {data.Source} | " +
                        $"r{data.RevisionBefore} -> r{data.RevisionAfter}");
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
                    Info($"[Snapshot] Recovered main snapshot from '{candidatePath}'.");
                }
                else
                {
                    Warn(
                        $"[Snapshot] Snapshot is readable at '{candidatePath}', " +
                        "but could not be restored as the main file.");
                }
            }
            catch (Exception ex)
            {
                Warn(
                    $"[Snapshot] Snapshot is readable at '{candidatePath}', " +
                    $"but could not be restored as the main file: {ex.Message}");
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

            // Candidate IS the .tmp file: move it, do not copy it onto itself
            // (the old code always failed this recovery path).
            if (string.Equals(candidatePath, temporaryPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadSnapshot(candidatePath, out SnapshotData tmpData) ||
                    (expectedData != null && !SnapshotMatches(tmpData, expectedData)))
                {
                    return false;
                }

                if (File.Exists(mainPath))
                    File.Delete(mainPath);

                File.Move(candidatePath, mainPath);

                return TryReadSnapshot(mainPath, out SnapshotData restoredTmp) &&
                       (expectedData == null || SnapshotMatches(restoredTmp, expectedData));
            }

            // Use a dedicated restore temp so an existing .tmp candidate
            // (possibly a newer in-progress save) is not clobbered.
            string restoreTempPath = mainPath + RestoreTemporaryFileSuffix;

            File.Copy(candidatePath, restoreTempPath, true);

            if (!TryReadSnapshot(restoreTempPath, out SnapshotData copiedData) ||
                (expectedData != null && !SnapshotMatches(copiedData, expectedData)))
            {
                TryDeleteFile(restoreTempPath);
                return false;
            }

            if (File.Exists(mainPath))
                File.Delete(mainPath);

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
                   string.Equals(left.WorkingCopyUrl, right.WorkingCopyUrl, StringComparison.Ordinal);
        }

        private static bool IsValidSnapshot(SnapshotData data)
        {
            return TryNormalizeSnapshot(data, out _, out _);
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
                error = "merge source is empty or contains control characters.";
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
                    error = "working copy URL contains control characters.";
                    return false;
                }
            }

            normalized = new SnapshotData
            {
                Source = source,
                RevisionBefore = before.ToString(),
                RevisionAfter = after.ToString(),
                RevisionList = revisionList,
                WorkingCopyUrl = workingCopyUrl,
                Timestamp = string.IsNullOrWhiteSpace(raw.Timestamp)
                    ? null
                    : raw.Timestamp.Trim()
            };

            return true;
        }

        private static string NormalizeUrl(string value)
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

            // Canonical digits only: no sign, no embedded spaces.
            // RevisionBefore may legitimately be 0 (first revision r1).
            if (value.Length == 0 || value.Any(c => !char.IsDigit(c)))
                return false;

            return long.TryParse(value, out revision) && revision >= 0;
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

            if (parts.Length > SvnMergeLimits.MaxUndoListRevisions)
                return false;

            var revisions = new List<long>();

            foreach (string part in parts)
            {
                if (!TryParseRevisionNumber(part, out long revision) ||
                    revision <= before ||
                    revision > after)
                {
                    return false;
                }

                revisions.Add(revision);
            }

            List<long> distinct = revisions
                .Distinct()
                .OrderBy(revision => revision)
                .ToList();

            if (distinct.Count == 0)
                return false;

            normalized = string.Join(",", distinct);
            return true;
        }

        private bool TryReadSnapshot(string path, out SnapshotData data)
        {
            data = null;

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            try
            {
                var fileInfo = new FileInfo(path);

                if (fileInfo.Length == 0 || fileInfo.Length > MaxSnapshotFileBytes)
                    return false;

                string json;
                using (var stream = new FileStream(
                           path,
                           FileMode.Open,
                           FileAccess.Read,
                           FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    json = reader.ReadToEnd();
                }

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
                // Quiet by design: callers probe main/backup/tmp and verify
                // writes; warning per probe only spams the console.
                return false;
            }
        }

        private string GetSnapshotFilePath()
        {
            try
            {
                string start = _getWcRoot?.Invoke();

                if (string.IsNullOrWhiteSpace(start))
                    return null;

                string current = Path.GetFullPath(start.Trim());

                if (File.Exists(current))
                    current = Path.GetDirectoryName(current);

                // Anchor moze byc podfolderem WC, a WorkingDir kontenerem.
                // Szukamy .svn w gore drzewa, jak robi to SVN.
                while (!string.IsNullOrWhiteSpace(current))
                {
                    string svnDirectory = Path.Combine(current, ".svn");

                    if (Directory.Exists(svnDirectory))
                    {
                        string path = Path.Combine(svnDirectory, SnapshotFileName);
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
                Warn($"[Snapshot] Could not resolve snapshot path: {ex.Message}");
                return null;
            }
        }

        private bool TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);

                return !File.Exists(path);
            }
            catch (Exception ex)
            {
                Warn($"[Snapshot] Could not delete '{path}': {ex.Message}");
                return false;
            }
        }

        private void Info(string message)
        {
            try
            {
                _logInfo?.Invoke(message);
            }
            catch
            {
            }
        }

        private void Warn(string message)
        {
            try
            {
                _logWarning?.Invoke(message);
            }
            catch
            {
            }
        }

        private sealed class SnapshotState
        {
            internal readonly string Source;
            internal readonly string RevisionBefore;
            internal readonly string RevisionAfter;
            internal readonly string RevisionList;
            internal readonly string WorkingCopyUrl;
            internal readonly string Path;

            private SnapshotState(
                string source,
                string revisionBefore,
                string revisionAfter,
                string revisionList,
                string workingCopyUrl,
                string path)
            {
                Source = source;
                RevisionBefore = revisionBefore;
                RevisionAfter = revisionAfter;
                RevisionList = revisionList;
                WorkingCopyUrl = workingCopyUrl;
                Path = path;
            }

            internal static SnapshotState FromData(SnapshotData data, string path)
            {
                return new SnapshotState(
                    data.Source,
                    data.RevisionBefore,
                    data.RevisionAfter,
                    data.RevisionList,
                    data.WorkingCopyUrl,
                    path);
            }

            internal SnapshotState WithPath(string path)
            {
                return new SnapshotState(
                    Source,
                    RevisionBefore,
                    RevisionAfter,
                    RevisionList,
                    WorkingCopyUrl,
                    path);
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
            public string Timestamp;
        }
    }
}
