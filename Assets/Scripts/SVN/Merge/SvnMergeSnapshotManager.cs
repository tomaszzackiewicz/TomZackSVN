using System;
using System.IO;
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

        private readonly Func<string> _getWcRoot;
        private readonly Action<string> _logInfo;
        private readonly Action<string> _logWarning;

        private static readonly object _fileLock = new object();

        public string LastMergeSource { get; private set; }
        public bool HasRollbackPoint { get; private set; }
        public string LastMergeRevisionBefore { get; private set; }
        public string LastMergeRevisionAfter { get; private set; }
        public string LastMergeRevisionList { get; private set; }
        public string LastMergeWorkingCopyUrl { get; private set; }

        public SvnMergeSnapshotManager(
            Func<string> getWcRoot,
            Action<string> logInfo,
            Action<string> logWarning)
        {
            _getWcRoot = getWcRoot;
            _logInfo = logInfo;
            _logWarning = logWarning;

            LoadRollbackSnapshot();
        }

        public void SetSnapshot(
            string source,
            string revBefore,
            string revAfter,
            string revisionList = null,
            string workingCopyUrl = null)
        {
            if (string.IsNullOrWhiteSpace(source))
                throw new ArgumentException("Merge source cannot be empty.", nameof(source));

            if (string.IsNullOrWhiteSpace(revBefore))
                throw new ArgumentException("Revision before cannot be empty.", nameof(revBefore));

            if (string.IsNullOrWhiteSpace(revAfter))
                throw new ArgumentException("Revision after cannot be empty.", nameof(revAfter));

            lock (_fileLock)
            {
                LastMergeSource = source;
                LastMergeRevisionBefore = revBefore;
                LastMergeRevisionAfter = revAfter;
                LastMergeRevisionList = revisionList;
                LastMergeWorkingCopyUrl = workingCopyUrl;
                HasRollbackPoint = true;
            }
        }

        public bool SaveRollbackSnapshot()
        {
            lock (_fileLock)
            {
                if (!HasRollbackPoint)
                {
                    Warn("[Snapshot] Nothing to save: no rollback point is set.");
                    return false;
                }

                return TrySaveRollbackSnapshot();
            }
        }

        private bool TrySaveRollbackSnapshot()
        {
            string path = GetSnapshotFilePath();
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string temporaryPath = path + TemporaryFileSuffix;
            string backupPath = path + BackupFileSuffix;

            var data = new SnapshotData
            {
                Source = LastMergeSource,
                RevisionBefore = LastMergeRevisionBefore,
                RevisionAfter = LastMergeRevisionAfter,
                RevisionList = LastMergeRevisionList,
                WorkingCopyUrl = LastMergeWorkingCopyUrl,
                Timestamp = DateTime.UtcNow.ToString("o")
            };

            if (!IsValidSnapshot(data))
            {
                Warn("[Snapshot] Refusing to save an incomplete snapshot.");
                return false;
            }

            try
            {
                string json = JsonUtility.ToJson(data, true);
                WriteAndFlush(temporaryPath, new UTF8Encoding(false).GetBytes(json));

                SnapshotData temporaryData;
                if (!TryReadSnapshot(temporaryPath, out temporaryData) ||
                    !SnapshotMatches(temporaryData, data))
                {
                    throw new IOException("Temporary snapshot failed verification.");
                }

                if (File.Exists(path))
                    ReplaceSnapshotFile(temporaryPath, path, backupPath);
                else
                    File.Move(temporaryPath, path);

                SnapshotData savedData;
                if (!TryReadSnapshot(path, out savedData) ||
                    !SnapshotMatches(savedData, data))
                {
                    throw new IOException("Saved snapshot failed verification.");
                }

                TryDeleteFile(temporaryPath);

                Info(
                    $"[Snapshot] Saved and verified → {LastMergeSource} | " +
                    $"r{LastMergeRevisionBefore} → r{LastMergeRevisionAfter}");

                return true;
            }
            catch (Exception ex)
            {
                Warn(
                    $"[Snapshot] Save failed. Recovery files were preserved where possible: {ex.Message}");
                return false;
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
            string backupPath)
        {
            try
            {
                File.Replace(temporaryPath, path, backupPath);
            }
            catch (PlatformNotSupportedException ex)
            {
                Warn($"[Snapshot] File.Replace is unsupported; using fallback: {ex.Message}");
                ReplaceWithFallback(temporaryPath, path, backupPath);
            }
            catch (NotSupportedException ex)
            {
                Warn($"[Snapshot] File.Replace is unsupported; using fallback: {ex.Message}");
                ReplaceWithFallback(temporaryPath, path, backupPath);
            }
            catch (IOException ex)
            {
                Warn($"[Snapshot] File.Replace failed; using fallback: {ex.Message}");
                ReplaceWithFallback(temporaryPath, path, backupPath);
            }
        }

        private void ReplaceWithFallback(
            string temporaryPath,
            string path,
            string backupPath)
        {
            bool movedOriginalToBackup = false;

            if (File.Exists(path))
            {
                SnapshotData currentData;
                bool mainIsValid = TryReadSnapshot(path, out currentData);

                SnapshotData backupData;
                bool backupIsValid = TryReadSnapshot(backupPath, out backupData);

                if (mainIsValid)
                {
                    if (File.Exists(backupPath))
                        File.Delete(backupPath);

                    File.Move(path, backupPath);
                    movedOriginalToBackup = true;
                }
                else if (backupIsValid)
                {
                    File.Delete(path);
                }
                else
                {
                    if (File.Exists(backupPath))
                        File.Delete(backupPath);

                    File.Delete(path);
                }
            }

            try
            {
                File.Move(temporaryPath, path);

                SnapshotData replacementData;
                if (!TryReadSnapshot(path, out replacementData))
                    throw new IOException("Replacement snapshot failed verification.");
            }
            catch
            {
                if (movedOriginalToBackup &&
                    File.Exists(backupPath) &&
                    !File.Exists(path))
                {
                    try
                    {
                        File.Move(backupPath, path);
                    }
                    catch (Exception restoreException)
                    {
                        Warn(
                            $"[Snapshot] Could not restore main file. " +
                            $"Backup remains available at '{backupPath}': {restoreException.Message}");
                    }
                }

                throw;
            }
        }

        public void ClearRollbackSnapshot()
        {
            lock (_fileLock)
            {
                HasRollbackPoint = false;
                LastMergeSource = null;
                LastMergeRevisionBefore = null;
                LastMergeRevisionAfter = null;
                LastMergeRevisionList = null;
                LastMergeWorkingCopyUrl = null;

                string path = GetSnapshotFilePath();
                bool allFilesRemoved = !string.IsNullOrWhiteSpace(path);

                if (allFilesRemoved)
                {
                    allFilesRemoved &= TryDeleteFile(path);
                    allFilesRemoved &= TryDeleteFile(path + TemporaryFileSuffix);
                    allFilesRemoved &= TryDeleteFile(path + BackupFileSuffix);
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

                if (allFilesRemoved)
                    Info("[Snapshot] Cleared from memory and disk.");
                else
                    Warn("[Snapshot] Cleared from memory, but disk cleanup was incomplete.");
            }
        }

        public void LoadRollbackSnapshot()
        {
            lock (_fileLock)
            {
                LoadFromFile();

                if (!HasRollbackPoint)
                    MigrateFromLegacyPlayerPrefs();
            }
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

                if (string.IsNullOrWhiteSpace(source) ||
                    string.IsNullOrWhiteSpace(revisionBefore) ||
                    string.IsNullOrWhiteSpace(revisionAfter))
                {
                    Warn(
                        "[Snapshot] Legacy PlayerPrefs snapshot is incomplete. " +
                        "Legacy values were kept for recovery.");
                    return;
                }

                SetSnapshot(source, revisionBefore, revisionAfter);

                string timestamp = PlayerPrefs.GetString(PrefMergeTimestamp, "unknown");
                Info(
                    $"[Snapshot] Migrating legacy PlayerPrefs snapshot → {source} | " +
                    $"r{revisionBefore} → r{revisionAfter} | Timestamp: {timestamp}");

                if (!SaveRollbackSnapshot())
                {
                    Warn(
                        "[Snapshot] Migration failed. Legacy PlayerPrefs values were preserved.");
                    return;
                }

                DeleteLegacyPlayerPrefs();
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
                    return;

                SnapshotData data;
                string loadedPath;

                if (TryReadSnapshot(path, out data))
                {
                    loadedPath = path;
                }
                else
                {
                    string backupPath = path + BackupFileSuffix;

                    if (TryReadSnapshot(backupPath, out data))
                    {
                        loadedPath = backupPath;
                        TryRestoreCandidate(backupPath, path);
                    }
                    else
                    {
                        string temporaryPath = path + TemporaryFileSuffix;

                        if (!TryReadSnapshot(temporaryPath, out data))
                            return;

                        loadedPath = temporaryPath;
                        TryRestoreCandidate(temporaryPath, path);
                    }
                }

                SetSnapshot(
                    data.Source,
                    data.RevisionBefore,
                    data.RevisionAfter,
                    data.RevisionList,
                    data.WorkingCopyUrl);

                Info(
                    $"[Snapshot] Loaded from '{loadedPath}': {data.Source} | " +
                    $"r{data.RevisionBefore} → r{data.RevisionAfter} | " +
                    $"Timestamp: {data.Timestamp}");
            }
        }

        private void TryRestoreCandidate(string candidatePath, string mainPath)
        {
            try
            {
                if (string.Equals(candidatePath, mainPath, StringComparison.OrdinalIgnoreCase))
                    return;

                string restoreTempPath = mainPath + TemporaryFileSuffix;

                File.Copy(candidatePath, restoreTempPath, true);

                SnapshotData copiedData;
                if (!TryReadSnapshot(restoreTempPath, out copiedData))
                {
                    Warn(
                        $"[Snapshot] Recovery copy could not be verified. " +
                        $"Source remains at '{candidatePath}'.");
                    return;
                }

                if (File.Exists(mainPath))
                    File.Delete(mainPath);

                File.Move(restoreTempPath, mainPath);

                SnapshotData restoredData;
                if (!TryReadSnapshot(mainPath, out restoredData))
                {
                    Warn(
                        $"[Snapshot] Recovery copy could not be verified. " +
                        $"Source remains at '{candidatePath}'.");
                    return;
                }

                Info($"[Snapshot] Recovered main snapshot from '{candidatePath}'.");
            }
            catch (Exception ex)
            {
                Warn(
                    $"[Snapshot] Snapshot is readable at '{candidatePath}', " +
                    $"but could not be restored as the main file: {ex.Message}");
            }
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
            return data != null &&
                   !string.IsNullOrWhiteSpace(data.Source) &&
                   !string.IsNullOrWhiteSpace(data.RevisionBefore) &&
                   !string.IsNullOrWhiteSpace(data.RevisionAfter);
        }

        private bool TryReadSnapshot(string path, out SnapshotData data)
        {
            data = null;

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                SnapshotData candidate = JsonUtility.FromJson<SnapshotData>(json);

                if (!IsValidSnapshot(candidate))
                {
                    Warn($"[Snapshot] Invalid snapshot file: {path}");
                    return false;
                }

                data = candidate;
                return true;
            }
            catch (Exception ex)
            {
                Warn($"[Snapshot] Could not read snapshot '{path}': {ex.Message}");
                return false;
            }
        }

        private string GetSnapshotFilePath()
        {
            try
            {
                string wcRoot = _getWcRoot?.Invoke();
                if (string.IsNullOrWhiteSpace(wcRoot))
                    return null;

                string fullWcRoot = Path.GetFullPath(wcRoot);
                string svnDirectory = Path.Combine(fullWcRoot, ".svn");

                if (!Directory.Exists(svnDirectory))
                {
                    Warn($"[Snapshot] Working copy .svn directory not found: {svnDirectory}");
                    return null;
                }

                return Path.Combine(svnDirectory, SnapshotFileName);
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