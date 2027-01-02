using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using UnityEngine;

namespace SVN.Core
{
    public enum SnapshotSource
    {
        Local = 0,
        SvnRevision = 1
    }

    [Serializable]
    public sealed class FileSnapshotEntry
    {
        public string Id;
        public SnapshotSource Source = SnapshotSource.Local;
        public string Revision;
        public string Author;
        public string TargetFullPath;
        public string OriginalFileName;
        public string StoredFileName;
        public string CreatedAtIso;
        public string Description;
        public long SizeBytes;

        // Added in manifest version 2. Old entries have an empty hash and
        // are still readable; new entries are verified before restore.
        public string Sha256;
        public bool IsPreRestoreBackup;
    }

    [Serializable]
    public sealed class FileSnapshotManifest
    {
        public int Version = 2;
        public string TargetFullPath;
        public string WorkingDir;
        public List<FileSnapshotEntry> Entries = new List<FileSnapshotEntry>();
    }

    public sealed class FileSnapshotOperationResult
    {
        public bool Success;
        public string ErrorMessage;
        public string BackupFullPath;
        public FileSnapshotEntry Entry;

        internal static FileSnapshotOperationResult Ok(
            FileSnapshotEntry entry = null,
            string backupFullPath = null)
        {
            return new FileSnapshotOperationResult
            {
                Success = true,
                Entry = entry,
                BackupFullPath = backupFullPath
            };
        }

        internal static FileSnapshotOperationResult Fail(
            string error,
            string backupFullPath = null)
        {
            return new FileSnapshotOperationResult
            {
                Success = false,
                ErrorMessage = string.IsNullOrWhiteSpace(error) ? "Operation failed." : error,
                BackupFullPath = backupFullPath
            };
        }
    }

    public sealed class FileSnapshotService
    {
        private const int ManifestVersion = 2;
        private const long MaxManifestBytes = 10L * 1024L * 1024L;
        private static readonly object ManifestLock = new object();
        private static readonly object RevisionCacheLock = new object();

        private readonly string _rootDir;
        private readonly string _workingDir;
        private readonly string _projectName;

        public string RootDirectory => _rootDir;
        public string WorkingDirectory => _workingDir;

        public FileSnapshotService(
            string workingDir,
            string persistentDataPath = null,
            string projectName = null)
        {
            string basePersistent = string.IsNullOrWhiteSpace(persistentDataPath)
                ? Application.persistentDataPath
                : persistentDataPath;

            _workingDir = string.IsNullOrWhiteSpace(workingDir)
                ? string.Empty
                : workingDir.Trim();
            _projectName = projectName;

            // Keep the old bucket naming so existing snapshots stay visible.
            string repoKey = ComputeShortHash(NormalizePathForBucket(workingDir), 12);
            string safeProject = ResolveProjectFolderName(workingDir, projectName);
            string projectBucket = safeProject + "_" + repoKey;

            _rootDir = Path.Combine(basePersistent, "FileSnapshots", projectBucket);
        }

        public string GetFileSnapshotDirectory(string fullPath) => GetFileDir(fullPath);

        public bool ResolveStoredSnapshotPath(
            string fullPath,
            FileSnapshotEntry entry,
            out string snapshotFullPath,
            out string errorMessage,
            bool requireExists = true)
        {
            snapshotFullPath = null;
            errorMessage = null;

            if (entry == null)
            {
                errorMessage = "Snapshot entry is missing.";
                return false;
            }

            if (entry.Source == SnapshotSource.SvnRevision)
            {
                errorMessage = "SVN revision entries do not have a local stored file.";
                return false;
            }

            string fileDir = GetFileDir(fullPath);
            if (!TryResolveStoredFileName(fileDir, entry.StoredFileName, out snapshotFullPath))
            {
                errorMessage = "Snapshot entry has an invalid stored file name.";
                snapshotFullPath = null;
                return false;
            }

            if (requireExists && !File.Exists(snapshotFullPath))
            {
                errorMessage = "Snapshot file does not exist: " + snapshotFullPath;
                return false;
            }

            return true;
        }

        public List<FileSnapshotEntry> GetSnapshots(string fullPath)
        {
            string targetPath = NormalizeTargetPath(fullPath);

            lock (ManifestLock)
            {
                FileSnapshotManifest manifest = LoadManifestLocked(targetPath);
                string fileDir = GetFileDir(targetPath);

                return manifest.Entries
                    .Where(entry =>
                        entry != null &&
                        TryResolveStoredFileName(fileDir, entry.StoredFileName, out string storedPath) &&
                        File.Exists(storedPath))
                    .OrderByDescending(entry => ParseCreatedAt(entry.CreatedAtIso))
                    .ThenByDescending(entry => entry.Id, StringComparer.Ordinal)
                    .ToList();
            }
        }

        public Task<List<FileSnapshotEntry>> GetSnapshotsAsync(
            string fullPath,
            CancellationToken token = default)
        {
            return Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return GetSnapshots(fullPath);
            }, token);
        }

        public FileSnapshotEntry CreateSnapshot(string fullPath, string description)
        {
            return CreateSnapshotAsync(fullPath, description, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        public Task<FileSnapshotEntry> CreateSnapshotAsync(
            string fullPath,
            string description,
            CancellationToken token = default)
        {
            return CreateSnapshotInternalAsync(fullPath, description, false, token);
        }

        private async Task<FileSnapshotEntry> CreateSnapshotInternalAsync(
            string fullPath,
            string description,
            bool isPreRestoreBackup,
            CancellationToken token)
        {
            string targetPath = NormalizeTargetPath(fullPath);
            if (!File.Exists(targetPath))
                throw new FileNotFoundException("Target file does not exist: '" + targetPath + "'.", targetPath);

            // Fail before copying if the manifest is corrupt and cannot be
            // recovered from .bak/.tmp.
            lock (ManifestLock)
            {
                LoadManifestLocked(targetPath);
            }

            string fileDir = GetFileDir(targetPath);
            Directory.CreateDirectory(fileDir);

            DateTime now = DateTime.Now;
            string id = Guid.NewGuid().ToString("N");
            string originalName = Path.GetFileName(targetPath);
            string safeBase = SanitizeFileNameWithoutExt(Path.GetFileNameWithoutExtension(targetPath));
            string ext = SanitizeExtension(Path.GetExtension(targetPath));
            string stamp = now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string storedName = safeBase + "_" + stamp + "_" + id + ext + ".snap";
            string destFile = Path.Combine(fileDir, storedName);
            string tempFile = Path.Combine(fileDir, ".tmp_" + id + ".snap");

            var sourceBefore = new FileInfo(targetPath);
            long lengthBefore = sourceBefore.Length;
            long writeTicksBefore = sourceBefore.LastWriteTimeUtc.Ticks;

            try
            {
                CopyResult copy = await CopyAndHashAsync(targetPath, tempFile, token)
                    .ConfigureAwait(false);

                var sourceAfter = new FileInfo(targetPath);
                if (!sourceAfter.Exists ||
                    sourceAfter.Length != lengthBefore ||
                    sourceAfter.LastWriteTimeUtc.Ticks != writeTicksBefore ||
                    copy.Length != lengthBefore)
                {
                    throw new IOException(
                        "Target file changed while the snapshot was being created. Try again.");
                }

                File.Move(tempFile, destFile);

                var entry = new FileSnapshotEntry
                {
                    Id = id,
                    Source = SnapshotSource.Local,
                    TargetFullPath = targetPath,
                    OriginalFileName = originalName,
                    StoredFileName = storedName,
                    CreatedAtIso = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    Description = NormalizeDescription(description, isPreRestoreBackup),
                    SizeBytes = copy.Length,
                    Sha256 = copy.Sha256,
                    IsPreRestoreBackup = isPreRestoreBackup
                };

                try
                {
                    lock (ManifestLock)
                    {
                        FileSnapshotManifest manifest = LoadManifestLocked(targetPath);
                        manifest.Entries.Insert(0, entry);
                        SaveManifestLocked(targetPath, manifest);
                    }
                }
                catch
                {
                    TryDeleteFile(destFile);
                    throw;
                }

                return entry;
            }
            finally
            {
                TryDeleteFile(tempFile);
            }
        }

        public bool RestoreSnapshot(
            string snapshotFullPath,
            string workingFilePath,
            bool createBackupBeforeRestore,
            out string backupFullPath,
            out string errorMessage)
        {
            FileSnapshotOperationResult result = RestoreSnapshotAsync(
                    snapshotFullPath,
                    workingFilePath,
                    createBackupBeforeRestore,
                    expectedSizeBytes: -1,
                    expectedSha256: null,
                    token: CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            backupFullPath = result.BackupFullPath;
            errorMessage = result.ErrorMessage;
            return result.Success;
        }

        public bool RestoreSnapshot(
            string snapshotFullPath,
            string workingFilePath,
            bool createBackupBeforeRestore = true)
        {
            return RestoreSnapshot(
                snapshotFullPath,
                workingFilePath,
                createBackupBeforeRestore,
                out _,
                out _);
        }

        public async Task<FileSnapshotOperationResult> RestoreSnapshotAsync(
            FileSnapshotEntry entry,
            string workingFilePath,
            bool createBackupBeforeRestore,
            CancellationToken token = default)
        {
            if (!ResolveStoredSnapshotPath(
                    workingFilePath,
                    entry,
                    out string snapshotFullPath,
                    out string error))
            {
                return FileSnapshotOperationResult.Fail(error);
            }

            return await RestoreSnapshotAsync(
                    snapshotFullPath,
                    workingFilePath,
                    createBackupBeforeRestore,
                    entry.SizeBytes,
                    entry.Sha256,
                    token)
                .ConfigureAwait(false);
        }

        public async Task<FileSnapshotOperationResult> RestoreSnapshotAsync(
            string snapshotFullPath,
            string workingFilePath,
            bool createBackupBeforeRestore,
            long expectedSizeBytes = -1,
            string expectedSha256 = null,
            CancellationToken token = default)
        {
            string backupFullPath = null;

            try
            {
                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(snapshotFullPath) || !File.Exists(snapshotFullPath))
                    return FileSnapshotOperationResult.Fail("Snapshot file does not exist.");

                if (string.IsNullOrWhiteSpace(workingFilePath))
                    return FileSnapshotOperationResult.Fail("Working file path is invalid.");

                string fullSnapshotPath = Path.GetFullPath(snapshotFullPath);
                string fullWorkingPath = NormalizeTargetPath(workingFilePath);

                if (string.Equals(fullSnapshotPath, fullWorkingPath, StringComparison.OrdinalIgnoreCase))
                    return FileSnapshotOperationResult.Ok();

                var snapshotInfo = new FileInfo(fullSnapshotPath);
                long snapshotLength = snapshotInfo.Length;

                if (expectedSizeBytes >= 0 && snapshotLength != expectedSizeBytes)
                {
                    return FileSnapshotOperationResult.Fail(
                        "Snapshot size mismatch. Expected " + expectedSizeBytes +
                        " bytes, found " + snapshotLength + " bytes.");
                }

                bool expectedEmpty =
                    expectedSizeBytes == 0 ||
                    string.Equals(expectedSha256, EmptySha256, StringComparison.OrdinalIgnoreCase);

                if (snapshotLength == 0 && !expectedEmpty)
                {
                    return FileSnapshotOperationResult.Fail(
                        "Snapshot file is empty and its expected size/hash is unknown. Restore aborted.");
                }

                string targetDir = Path.GetDirectoryName(fullWorkingPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);

                if (createBackupBeforeRestore && File.Exists(fullWorkingPath))
                {
                    try
                    {
                        FileSnapshotEntry backupEntry = await CreateSnapshotInternalAsync(
                                fullWorkingPath,
                                "Pre-restore backup " +
                                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                                true,
                                token)
                            .ConfigureAwait(false);

                        if (!ResolveStoredSnapshotPath(
                                fullWorkingPath,
                                backupEntry,
                                out backupFullPath,
                                out string backupError))
                        {
                            return FileSnapshotOperationResult.Fail(
                                "Pre-restore backup was created but could not be resolved: " + backupError);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        return FileSnapshotOperationResult.Fail(
                            "Failed to create pre-restore backup: " + ex.Message);
                    }
                }

                string tempTarget =
                    fullWorkingPath + ".restore_tmp_" + Guid.NewGuid().ToString("N");

                try
                {
                    CopyResult copy = await CopyAndHashAsync(fullSnapshotPath, tempTarget, token)
                        .ConfigureAwait(false);

                    if (copy.Length != snapshotLength)
                    {
                        return FileSnapshotOperationResult.Fail(
                            "Restored temp file size mismatch. Restore aborted.",
                            backupFullPath);
                    }

                    if (!string.IsNullOrWhiteSpace(expectedSha256) &&
                        !string.Equals(copy.Sha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return FileSnapshotOperationResult.Fail(
                            "Snapshot SHA-256 mismatch. Restore aborted.",
                            backupFullPath);
                    }

                    token.ThrowIfCancellationRequested();
                    ClearReadOnlyIfNeeded(fullWorkingPath);

                    if (File.Exists(fullWorkingPath))
                    {
                        File.Replace(
                            tempTarget,
                            fullWorkingPath,
                            destinationBackupFileName: null,
                            ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tempTarget, fullWorkingPath);
                    }

                    return FileSnapshotOperationResult.Ok(backupFullPath: backupFullPath);
                }
                finally
                {
                    TryDeleteFile(tempTarget);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (IOException ex)
            {
                return FileSnapshotOperationResult.Fail(
                    "File is locked or in use: " + ex.Message,
                    backupFullPath);
            }
            catch (UnauthorizedAccessException ex)
            {
                return FileSnapshotOperationResult.Fail(
                    "Access denied while restoring snapshot: " + ex.Message,
                    backupFullPath);
            }
            catch (Exception ex)
            {
                return FileSnapshotOperationResult.Fail(
                    "Restore failed: " + ex.Message,
                    backupFullPath);
            }
        }

        public bool DeleteSnapshot(string fullPath, string snapshotId)
        {
            return DeleteSnapshot(fullPath, snapshotId, out _);
        }

        public bool DeleteSnapshot(string fullPath, string snapshotId, out string errorMessage)
        {
            FileSnapshotOperationResult result = DeleteSnapshotCore(fullPath, snapshotId);
            errorMessage = result.ErrorMessage;
            return result.Success;
        }

        public Task<FileSnapshotOperationResult> DeleteSnapshotAsync(
            string fullPath,
            string snapshotId,
            CancellationToken token = default)
        {
            return Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                return DeleteSnapshotCore(fullPath, snapshotId);
            }, token);
        }

        private FileSnapshotOperationResult DeleteSnapshotCore(string fullPath, string snapshotId)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(snapshotId))
                return FileSnapshotOperationResult.Fail("Target path or snapshot id is missing.");

            string targetPath = NormalizeTargetPath(fullPath);

            lock (ManifestLock)
            {
                FileSnapshotManifest manifest;
                try
                {
                    manifest = LoadManifestLocked(targetPath);
                }
                catch (Exception ex)
                {
                    return FileSnapshotOperationResult.Fail(ex.Message);
                }

                FileSnapshotEntry entry = manifest.Entries.FirstOrDefault(
                    e => e != null && string.Equals(e.Id, snapshotId, StringComparison.Ordinal));

                if (entry == null)
                    return FileSnapshotOperationResult.Fail("Snapshot not found: " + snapshotId);

                string fileDir = GetFileDir(targetPath);
                bool validStoredName = TryResolveStoredFileName(
                    fileDir,
                    entry.StoredFileName,
                    out string snapFile);

                if (validStoredName && File.Exists(snapFile))
                {
                    try
                    {
                        ClearReadOnlyIfNeeded(snapFile);
                        File.Delete(snapFile);
                    }
                    catch (Exception ex)
                    {
                        return FileSnapshotOperationResult.Fail(
                            "Could not delete snapshot file. Manifest entry was kept: " + ex.Message);
                    }
                }

                manifest.Entries.RemoveAll(
                    e => e != null && string.Equals(e.Id, snapshotId, StringComparison.Ordinal));

                try
                {
                    SaveManifestLocked(targetPath, manifest);
                }
                catch (Exception ex)
                {
                    return FileSnapshotOperationResult.Fail(
                        "Snapshot file was deleted, but manifest could not be saved: " + ex.Message);
                }

                return FileSnapshotOperationResult.Ok(entry);
            }
        }

        public async Task<List<FileSnapshotEntry>> GetSvnRevisionSnapshotsAsync(
            string workingDir,
            string fullPath,
            int limit = 15,
            CancellationToken token = default)
        {
            var result = new List<FileSnapshotEntry>();

            if (string.IsNullOrWhiteSpace(workingDir) || string.IsNullOrWhiteSpace(fullPath))
                return result;

            string root = Path.GetFullPath(workingDir.Trim());
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException("Working directory does not exist: " + root);

            string targetPath = NormalizeTargetPathForRoot(root, fullPath);
            string relPath = GetRelativePathInsideRoot(root, targetPath);
            int safeLimit = Math.Clamp(limit, 1, 100);

            string xml = await SvnRunner.RunAsync(
                    "log --xml -l " + safeLimit.ToString(CultureInfo.InvariantCulture) +
                    " " + QuoteSvnArg(relPath + "@"),
                    root,
                    true,
                    token)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(xml))
                return result;

            XmlDocument doc = LoadXmlSecure(xml);
            XmlNodeList logEntries = doc.SelectNodes("//logentry");
            if (logEntries == null)
                return result;

            string fileName = Path.GetFileName(targetPath);

            foreach (XmlNode node in logEntries)
            {
                token.ThrowIfCancellationRequested();

                string rev = node.Attributes?["revision"]?.Value?.Trim() ?? string.Empty;
                if (!TryParseRevision(rev, out long revisionNumber))
                    continue;

                string author = node.SelectSingleNode("author")?.InnerText?.Trim() ?? string.Empty;
                string dateRaw = node.SelectSingleNode("date")?.InnerText?.Trim() ?? string.Empty;
                string msg = (node.SelectSingleNode("msg")?.InnerText ?? string.Empty).Trim();
                if (msg.Length > 80)
                    msg = msg.Substring(0, 80) + "...";

                string formattedDate = DateTime.TryParse(
                        dateRaw,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal,
                        out DateTime dt)
                    ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : dateRaw;

                string description = string.IsNullOrWhiteSpace(msg)
                    ? "SVN r" + revisionNumber + (author.Length > 0 ? " (" + author + ")" : string.Empty)
                    : "SVN r" + revisionNumber + (author.Length > 0 ? " · " + author : string.Empty) + ": " + msg;

                result.Add(new FileSnapshotEntry
                {
                    Id = "svn_r" + revisionNumber.ToString(CultureInfo.InvariantCulture),
                    Source = SnapshotSource.SvnRevision,
                    Revision = revisionNumber.ToString(CultureInfo.InvariantCulture),
                    Author = author,
                    TargetFullPath = targetPath,
                    OriginalFileName = fileName,
                    StoredFileName = string.Empty,
                    CreatedAtIso = formattedDate,
                    Description = description,
                    SizeBytes = -1
                });
            }

            return result;
        }

        public async Task<string> MaterializeRevisionToTempAsync(
            string workingDir,
            string fullPath,
            string revision,
            CancellationToken token = default)
        {
            if (!TryParseRevision(revision, out long revisionNumber) || revisionNumber <= 0)
                throw new ArgumentException("Invalid SVN revision: '" + revision + "'.", nameof(revision));

            if (string.IsNullOrWhiteSpace(workingDir) || string.IsNullOrWhiteSpace(fullPath))
                throw new ArgumentException("Working directory and file path are required.");

            string root = Path.GetFullPath(workingDir.Trim());
            if (!Directory.Exists(root))
                throw new DirectoryNotFoundException("Working directory does not exist: " + root);

            string targetPath = NormalizeTargetPathForRoot(root, fullPath);
            string relPath = GetRelativePathInsideRoot(root, targetPath);

            string cacheDir = Path.Combine(_rootDir, "_svn_rev_cache");
            Directory.CreateDirectory(cacheDir);

            string safeName = SanitizeFileNameWithoutExt(Path.GetFileNameWithoutExtension(targetPath));
            string ext = SanitizeExtension(Path.GetExtension(targetPath));
            string cacheKey = ComputeShortHash(
                NormalizePathForKey(root) + "|" + relPath.ToLowerInvariant() + "|" +
                revisionNumber.ToString(CultureInfo.InvariantCulture),
                16);
            string cacheFile = Path.Combine(
                cacheDir,
                safeName + "_" + cacheKey + "_r" +
                revisionNumber.ToString(CultureInfo.InvariantCulture) + ext);
            string exportTemp = Path.Combine(
                cacheDir,
                ".export_" + Guid.NewGuid().ToString("N") + ext);

            try
            {
                // svn export writes the file itself, so binary content never
                // passes through a decoded string. The peg revision makes
                // the path resolve as it existed in that revision.
                string args =
                    "export --force -r " +
                    revisionNumber.ToString(CultureInfo.InvariantCulture) + " " +
                    QuoteSvnArg(relPath + "@" + revisionNumber.ToString(CultureInfo.InvariantCulture)) +
                    " " + QuoteSvnArg(exportTemp);

                await SvnRunner.RunAsync(args, root, true, token).ConfigureAwait(false);

                if (Directory.Exists(exportTemp))
                {
                    TryDeleteDirectory(exportTemp);
                    throw new IOException("SVN export produced a directory instead of a file.");
                }

                if (!File.Exists(exportTemp))
                    throw new IOException("SVN export did not produce a file for r" + revisionNumber + ".");

                lock (RevisionCacheLock)
                {
                    ClearReadOnlyIfNeeded(cacheFile);
                    TryDeleteFile(cacheFile);
                    File.Move(exportTemp, cacheFile);
                }

                CleanupRevisionCache(cacheDir, cacheFile);
                return cacheFile;
            }
            finally
            {
                TryDeleteFile(exportTemp);
                TryDeleteDirectory(exportTemp);
            }
        }

        private FileSnapshotManifest LoadManifestLocked(string targetPath)
        {
            string manifestPath = GetManifestPath(targetPath);
            string backupPath = manifestPath + ".bak";
            string tempPath = manifestPath + ".tmp";

            bool anyFileExists =
                File.Exists(manifestPath) ||
                File.Exists(backupPath) ||
                File.Exists(tempPath);

            if (!anyFileExists)
            {
                return new FileSnapshotManifest
                {
                    Version = ManifestVersion,
                    TargetFullPath = targetPath,
                    WorkingDir = _workingDir,
                    Entries = new List<FileSnapshotEntry>()
                };
            }

            var errors = new List<string>();

            if (TryLoadManifestFile(manifestPath, targetPath, out FileSnapshotManifest manifest, out string error))
                return manifest;
            if (error != null) errors.Add(error);

            if (TryLoadManifestFile(backupPath, targetPath, out manifest, out error))
            {
                TryRestoreManifestCandidate(backupPath, manifestPath);
                return manifest;
            }
            if (error != null) errors.Add(error);

            if (TryLoadManifestFile(tempPath, targetPath, out manifest, out error))
            {
                TryRestoreManifestCandidate(tempPath, manifestPath);
                return manifest;
            }
            if (error != null) errors.Add(error);

            throw new InvalidDataException(
                "Snapshot manifest is corrupt and could not be recovered: " +
                string.Join(" | ", errors));
        }

        private bool TryLoadManifestFile(
            string path,
            string targetPath,
            out FileSnapshotManifest manifest,
            out string error)
        {
            manifest = null;
            error = null;

            if (!File.Exists(path))
                return false;

            try
            {
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > MaxManifestBytes)
                {
                    error = path + ": invalid size " + info.Length;
                    return false;
                }

                string json = File.ReadAllText(path, Encoding.UTF8);
                FileSnapshotManifest parsed = JsonUtility.FromJson<FileSnapshotManifest>(json);
                if (parsed == null)
                {
                    error = path + ": empty JSON";
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(parsed.TargetFullPath) &&
                    !PathsEqual(parsed.TargetFullPath, targetPath))
                {
                    error = path + ": manifest belongs to another target file";
                    return false;
                }

                parsed.Version = Math.Max(ManifestVersion, parsed.Version);
                parsed.TargetFullPath = targetPath;
                if (string.IsNullOrWhiteSpace(parsed.WorkingDir))
                    parsed.WorkingDir = _workingDir;
                parsed.Entries = ValidateEntries(parsed.Entries, targetPath);

                manifest = parsed;
                return true;
            }
            catch (Exception ex)
            {
                error = path + ": " + ex.Message;
                return false;
            }
        }

        private static List<FileSnapshotEntry> ValidateEntries(
            List<FileSnapshotEntry> entries,
            string targetPath)
        {
            var result = new List<FileSnapshotEntry>();
            if (entries == null)
                return result;

            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (FileSnapshotEntry entry in entries)
            {
                if (entry == null)
                    continue;
                if (string.IsNullOrWhiteSpace(entry.Id) || !seenIds.Add(entry.Id))
                    continue;
                if (!IsValidStoredFileName(entry.StoredFileName))
                    continue;
                if (!string.IsNullOrWhiteSpace(entry.TargetFullPath) &&
                    !PathsEqual(entry.TargetFullPath, targetPath))
                    continue;
                if (entry.SizeBytes < 0)
                    continue;

                entry.Source = SnapshotSource.Local;
                entry.TargetFullPath = targetPath;
                entry.Description = NormalizeDescription(entry.Description, entry.IsPreRestoreBackup);
                result.Add(entry);
            }

            return result;
        }

        private void SaveManifestLocked(string targetPath, FileSnapshotManifest manifest)
        {
            string manifestPath = GetManifestPath(targetPath);
            string dir = Path.GetDirectoryName(manifestPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            manifest.Version = ManifestVersion;
            manifest.TargetFullPath = targetPath;
            manifest.WorkingDir = _workingDir;
            manifest.Entries = ValidateEntries(manifest.Entries, targetPath);

            string json = JsonUtility.ToJson(manifest, true);
            string tempPath = manifestPath + ".tmp";
            string backupPath = manifestPath + ".bak";

            WriteAndFlush(tempPath, new UTF8Encoding(false).GetBytes(json));

            if (!TryLoadManifestFile(tempPath, targetPath, out _, out string verifyError))
            {
                TryDeleteFile(tempPath);
                throw new IOException("Temporary snapshot manifest failed verification: " + verifyError);
            }

            if (!File.Exists(manifestPath))
            {
                File.Move(tempPath, manifestPath);
                return;
            }

            try
            {
                File.Replace(tempPath, manifestPath, backupPath, ignoreMetadataErrors: true);
            }
            catch (Exception replaceException)
            {
                if (TryLoadManifestFile(manifestPath, targetPath, out FileSnapshotManifest current, out _) &&
                    ManifestLooksLike(current, manifest))
                {
                    TryDeleteFile(tempPath);
                    return;
                }

                // Fallback for filesystems where File.Replace is unavailable.
                bool movedMainToBackup = false;
                try
                {
                    TryDeleteFile(backupPath);
                    File.Move(manifestPath, backupPath);
                    movedMainToBackup = true;
                    File.Move(tempPath, manifestPath);
                }
                catch
                {
                    if (movedMainToBackup && !File.Exists(manifestPath) && File.Exists(backupPath))
                    {
                        try { File.Move(backupPath, manifestPath); }
                        catch { }
                    }

                    throw new IOException(
                        "Could not replace snapshot manifest: " + replaceException.Message,
                        replaceException);
                }
            }
        }

        private static bool ManifestLooksLike(
            FileSnapshotManifest left,
            FileSnapshotManifest right)
        {
            if (left == null || right == null)
                return false;
            if (left.Entries.Count != right.Entries.Count)
                return false;
            if (left.Entries.Count == 0)
                return true;

            return string.Equals(left.Entries[0].Id, right.Entries[0].Id, StringComparison.Ordinal);
        }

        private static void TryRestoreManifestCandidate(string candidatePath, string manifestPath)
        {
            string restoreTemp = manifestPath + ".restore_tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                File.Copy(candidatePath, restoreTemp, overwrite: false);
                if (File.Exists(manifestPath))
                {
                    File.Replace(
                        restoreTemp,
                        manifestPath,
                        destinationBackupFileName: null,
                        ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(restoreTemp, manifestPath);
                }
            }
            catch
            {
                TryDeleteFile(restoreTemp);
            }
        }

        private string GetFileDir(string fullPath)
        {
            string targetPath = NormalizeTargetPath(fullPath);
            string norm = NormalizePathForKey(targetPath);
            string fileNameSafe = SanitizeFileNameWithoutExt(Path.GetFileName(norm));
            string pathHash = ComputeShortHash(norm, 10);
            return Path.Combine(_rootDir, fileNameSafe + "_" + pathHash);
        }

        private string GetManifestPath(string fullPath) =>
            Path.Combine(GetFileDir(fullPath), "manifest.json");

        private string NormalizeTargetPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return string.Empty;

            string raw = fullPath.Trim();
            if (Path.IsPathRooted(raw))
                return Path.GetFullPath(raw);

            if (!string.IsNullOrWhiteSpace(_workingDir))
                return Path.GetFullPath(Path.Combine(_workingDir, raw));

            return Path.GetFullPath(raw);
        }

        private static string NormalizeTargetPathForRoot(string root, string fullPath)
        {
            string raw = fullPath.Trim();
            return Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(root, raw));
        }

        private static string GetRelativePathInsideRoot(string root, string targetPath)
        {
            string rootNorm = root.Replace('\\', '/').TrimEnd('/');
            string targetNorm = targetPath.Replace('\\', '/');

            if (!targetNorm.StartsWith(rootNorm + "/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("File is outside the working copy: " + targetPath);

            return targetNorm.Substring(rootNorm.Length + 1);
        }

        private static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;

            try
            {
                return string.Equals(
                    Path.GetFullPath(left.Trim()).Replace('\\', '/').TrimEnd('/'),
                    Path.GetFullPath(right.Trim()).Replace('\\', '/').TrimEnd('/'),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool IsValidStoredFileName(string storedFileName)
        {
            if (string.IsNullOrWhiteSpace(storedFileName))
                return false;

            string trimmed = storedFileName.Trim();
            if (trimmed == "." || trimmed == "..")
                return false;
            if (trimmed.IndexOf('/') >= 0 || trimmed.IndexOf('\\') >= 0)
                return false;

            return string.Equals(
                Path.GetFileName(trimmed),
                trimmed,
                StringComparison.Ordinal);
        }

        private static bool TryResolveStoredFileName(
            string fileDir,
            string storedFileName,
            out string fullPath)
        {
            fullPath = null;
            if (!IsValidStoredFileName(storedFileName))
                return false;

            string dirFull = Path.GetFullPath(fileDir);
            string candidate = Path.GetFullPath(Path.Combine(dirFull, storedFileName.Trim()));
            string dirPrefix = dirFull.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!candidate.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                return false;

            fullPath = candidate;
            return true;
        }

        private static string NormalizeDescription(string description, bool isPreRestoreBackup)
        {
            string value = string.IsNullOrWhiteSpace(description)
                ? (isPreRestoreBackup ? "Pre-restore backup" : "Manual snapshot")
                : description.Trim();

            return value.Length > 500 ? value.Substring(0, 500) : value;
        }

        private static DateTime ParseCreatedAt(string value)
        {
            return DateTime.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal,
                    out DateTime parsed)
                ? parsed
                : DateTime.MinValue;
        }

        private static bool TryParseRevision(string value, out long revision)
        {
            revision = 0;
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string trimmed = value.Trim();
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (trimmed[i] < '0' || trimmed[i] > '9')
                    return false;
            }

            return long.TryParse(
                trimmed,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out revision);
        }

        private static XmlDocument LoadXmlSecure(string xml)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreWhitespace = false
            };

            using (var stringReader = new StringReader(xml))
            using (XmlReader reader = XmlReader.Create(stringReader, settings))
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.Load(reader);
                return doc;
            }
        }

        private static string QuoteSvnArg(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "\"\"";

            string escaped = SVNShared.EscapeSvnArg(value);
            if (escaped.Length >= 2 &&
                escaped.StartsWith("\"", StringComparison.Ordinal) &&
                escaped.EndsWith("\"", StringComparison.Ordinal))
            {
                return escaped;
            }

            return "\"" + escaped + "\"";
        }

        private static void CleanupRevisionCache(string cacheDir, string keepFile)
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.AddDays(-30);
                foreach (string file in Directory.GetFiles(cacheDir))
                {
                    if (string.Equals(file, keepFile, StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                        {
                            ClearReadOnlyIfNeeded(file);
                            File.Delete(file);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private static async Task<CopyResult> CopyAndHashAsync(
            string sourcePath,
            string destPath,
            CancellationToken token)
        {
            string destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);

            using (var source = new FileStream(
                       sourcePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete,
                       81920,
                       useAsync: true))
            using (var dest = new FileStream(
                       destPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       81920,
                       useAsync: true))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int read;

                while ((read = await source.ReadAsync(buffer, 0, buffer.Length, token)
                           .ConfigureAwait(false)) > 0)
                {
                    await dest.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    total += read;
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                await dest.FlushAsync(token).ConfigureAwait(false);

                return new CopyResult
                {
                    Length = total,
                    Sha256 = ToHex(sha.Hash)
                };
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

        private static string NormalizePathForBucket(string path) =>
            (path ?? string.Empty).Replace('\\', '/').Trim().ToLowerInvariant();

        private static string NormalizePathForKey(string path) =>
            (path ?? string.Empty).Replace('\\', '/').Trim().TrimEnd('/').ToLowerInvariant();

        private static string ResolveProjectFolderName(string workingDir, string projectName)
        {
            string candidate = projectName;

            if (string.IsNullOrWhiteSpace(candidate) && !string.IsNullOrWhiteSpace(workingDir))
            {
                string trimmed = workingDir.TrimEnd('\\', '/');
                candidate = Path.GetFileName(trimmed);
            }

            if (string.IsNullOrWhiteSpace(candidate))
                return "UnknownProject";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(candidate.Length);
            foreach (char c in candidate)
                sb.Append(invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c);

            string clean = sb.ToString().Trim('_');
            if (string.IsNullOrEmpty(clean))
                clean = "UnknownProject";

            return clean.Length > 40 ? clean.Substring(0, 40) : clean;
        }

        private static string SanitizeFileNameWithoutExt(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "file";

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c);

            string result = sb.ToString().Trim('_');
            if (string.IsNullOrEmpty(result))
                result = "file";

            return result.Length > 48 ? result.Substring(0, 48) : result;
        }

        private static string SanitizeExtension(string ext)
        {
            if (string.IsNullOrWhiteSpace(ext))
                return string.Empty;

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(ext.Length);
            foreach (char c in ext)
            {
                if (!invalid.Contains(c) && !char.IsWhiteSpace(c))
                    sb.Append(c);
            }

            string clean = sb.ToString().Trim('.');
            if (clean.Length == 0)
                return string.Empty;
            if (clean.Length > 16)
                clean = clean.Substring(0, 16);

            return "." + clean;
        }

        private static void ClearReadOnlyIfNeeded(string filePath)
        {
            if (!File.Exists(filePath))
                return;

            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    ClearReadOnlyIfNeeded(path);
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
            }
        }

        private static string ComputeShortHash(string input, int length)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                string hex = ToHex(hash);
                return hex.Substring(0, Math.Clamp(length, 4, hex.Length));
            }
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null)
                return string.Empty;

            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private const string EmptySha256 =
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        private struct CopyResult
        {
            public long Length;
            public string Sha256;
        }
    }
}
