using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    }

    [Serializable]
    public sealed class FileSnapshotManifest
    {
        public List<FileSnapshotEntry> Entries = new();
    }

    public sealed class FileSnapshotService
    {
        private readonly string _rootDir;

        public FileSnapshotService(
           string workingDir,
           string persistentDataPath = null,
           string projectName = null)
        {
            string basePersistent = string.IsNullOrWhiteSpace(persistentDataPath)
                ? Application.persistentDataPath
                : persistentDataPath;

            string repoKey = ComputeShortHash(NormalizePath(workingDir), 12);
            string safeProject = ResolveProjectFolderName(workingDir, projectName);
            string projectBucket = $"{safeProject}_{repoKey}";

            _rootDir = Path.Combine(basePersistent, "FileSnapshots", projectBucket);
        }

        public string GetFileSnapshotDirectory(string fullPath) => GetFileDir(fullPath);

        public List<FileSnapshotEntry> GetSnapshots(string fullPath)
        {
            string manifestPath = GetManifestPath(fullPath);
            if (!File.Exists(manifestPath))
                return new List<FileSnapshotEntry>();

            string json = File.ReadAllText(manifestPath, Encoding.UTF8);
            var manifest = JsonUtility.FromJson<FileSnapshotManifest>(json);
            return manifest?.Entries ?? new List<FileSnapshotEntry>();
        }

        public FileSnapshotEntry CreateSnapshot(string fullPath, string description)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
                throw new FileNotFoundException($"Target file does not exist: '{fullPath}'.", fullPath);

            string fileDir = GetFileDir(fullPath);
            Directory.CreateDirectory(fileDir);

            DateTime now = DateTime.Now;
            string shortId = Guid.NewGuid().ToString("N").Substring(0, 8);
            string originalName = Path.GetFileName(fullPath);
            string safeBase = SanitizeFileNameWithoutExt(Path.GetFileNameWithoutExtension(fullPath));
            string ext = SanitizeExtension(Path.GetExtension(fullPath));
            string stamp = now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            string storedName = $"{safeBase}_{stamp}_{shortId}{ext}.snap";
            string destFile = Path.Combine(fileDir, storedName);

            File.Copy(fullPath, destFile, overwrite: true);
            var info = new FileInfo(destFile);

            var entry = new FileSnapshotEntry
            {
                Id = shortId,
                TargetFullPath = fullPath,
                OriginalFileName = originalName,
                StoredFileName = storedName,
                CreatedAtIso = now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Description = string.IsNullOrWhiteSpace(description) ? "Manual snapshot" : description.Trim(),
                SizeBytes = info.Length
            };

            var manifest = LoadOrCreateManifest(fullPath);
            manifest.Entries.Insert(0, entry);
            SaveManifest(fullPath, manifest);
            return entry;
        }

        public bool RestoreSnapshot(
    string snapshotFullPath,
    string workingFilePath,
    bool createBackupBeforeRestore,
    out string backupFullPath,
    out string errorMessage)
        {
            backupFullPath = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(snapshotFullPath) || !File.Exists(snapshotFullPath))
            {
                errorMessage = "Snapshot file does not exist.";
                return false;
            }

            FileInfo snapInfo;
            try
            {
                snapInfo = new FileInfo(snapshotFullPath);
                if (snapInfo.Length <= 0)
                {
                    errorMessage = "Snapshot file is empty (0 bytes) — restore aborted.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"Cannot inspect snapshot file: {ex.Message}";
                return false;
            }

            if (string.IsNullOrWhiteSpace(workingFilePath))
            {
                errorMessage = "Working file path is invalid.";
                return false;
            }

            string fullWorkingPath;
            try
            {
                fullWorkingPath = Path.GetFullPath(workingFilePath);
                string targetDir = Path.GetDirectoryName(fullWorkingPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);
            }
            catch (Exception ex)
            {
                errorMessage = $"Invalid target directory: {ex.Message}";
                return false;
            }

            // 1. Opcjonalny auto-backup przed nadpisaniem — musi się udać przed Restore
            if (createBackupBeforeRestore && File.Exists(fullWorkingPath))
            {
                try
                {
                    FileInfo workingInfo = new FileInfo(fullWorkingPath);
                    if (workingInfo.Length > 0)
                    {
                        string snapshotsBaseDir = Path.GetDirectoryName(snapshotFullPath);
                        if (string.IsNullOrWhiteSpace(snapshotsBaseDir))
                            snapshotsBaseDir = Path.GetDirectoryName(fullWorkingPath);

                        string backupsDir = Path.Combine(snapshotsBaseDir, "_restore_backups");
                        Directory.CreateDirectory(backupsDir);

                        string safeName = Path.GetFileName(fullWorkingPath);
                        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                        string candidateBackup = Path.Combine(backupsDir, $"{safeName}.{stamp}.bak");

                        File.Copy(fullWorkingPath, candidateBackup, overwrite: true);

                        FileInfo backupInfo = new FileInfo(candidateBackup);
                        if (!backupInfo.Exists || backupInfo.Length != workingInfo.Length)
                        {
                            errorMessage = "Auto-backup verification failed — restore aborted.";
                            return false;
                        }

                        backupFullPath = candidateBackup;
                    }
                }
                catch (Exception ex)
                {
                    errorMessage = $"Failed to create pre-restore backup: {ex.Message}";
                    return false;
                }
            }

            // 2. Nadpisanie pliku roboczego z obsługą ReadOnly i blokad I/O
            try
            {
                if (File.Exists(fullWorkingPath))
                {
                    FileAttributes attrs = File.GetAttributes(fullWorkingPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(fullWorkingPath, attrs & ~FileAttributes.ReadOnly);
                }

                string tempTarget = fullWorkingPath + ".restore_tmp";
                File.Copy(snapshotFullPath, tempTarget, overwrite: true);

                FileInfo tempInfo = new FileInfo(tempTarget);
                if (!tempInfo.Exists || tempInfo.Length != snapInfo.Length)
                {
                    try { File.Delete(tempTarget); } catch { }
                    errorMessage = "Restored temp file size mismatch — restore aborted.";
                    return false;
                }

                if (File.Exists(fullWorkingPath))
                    File.Replace(tempTarget, fullWorkingPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(tempTarget, fullWorkingPath);

                return true;
            }
            catch (IOException ex)
            {
                errorMessage = $"File is locked or in use: {ex.Message}";
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                errorMessage = $"Access denied while restoring snapshot: {ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"Restore failed: {ex.Message}";
                return false;
            }
        }

        public bool RestoreSnapshot(string snapshotFullPath, string workingFilePath, bool createBackupBeforeRestore = true)
        {
            return RestoreSnapshot(snapshotFullPath, workingFilePath, createBackupBeforeRestore, out _, out _);
        }

        private string GetFileDir(string fullPath)
        {
            string norm = NormalizePath(fullPath);
            string fileNameSafe = SanitizeFileNameWithoutExt(Path.GetFileName(norm));
            string pathHash = ComputeShortHash(norm, 10);
            return Path.Combine(_rootDir, $"{fileNameSafe}_{pathHash}");
        }

        private string GetManifestPath(string fullPath) =>
            Path.Combine(GetFileDir(fullPath), "manifest.json");

        private FileSnapshotManifest LoadOrCreateManifest(string fullPath)
        {
            string path = GetManifestPath(fullPath);
            if (!File.Exists(path))
                return new FileSnapshotManifest();

            string json = File.ReadAllText(path, Encoding.UTF8);
            return JsonUtility.FromJson<FileSnapshotManifest>(json) ?? new FileSnapshotManifest();
        }

        private void SaveManifest(string fullPath, FileSnapshotManifest manifest)
        {
            string path = GetManifestPath(fullPath);
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(path, JsonUtility.ToJson(manifest, true), new UTF8Encoding(false));
        }

        private static string NormalizePath(string path) =>
            (path ?? string.Empty).Replace('\\', '/').Trim().ToLowerInvariant();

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
                if (!invalid.Contains(c)) sb.Append(c);

            string clean = sb.ToString();
            return clean.StartsWith(".", StringComparison.Ordinal) ? clean : "." + clean;
        }

        private static void ClearReadOnlyIfNeeded(string filePath)
        {
            if (!File.Exists(filePath)) return;
            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
        }

        private static string ComputeShortHash(string input, int length)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
                sb.Append(b.ToString("x2"));
            return sb.ToString().Substring(0, Math.Clamp(length, 4, sb.Length));
        }

        public bool DeleteSnapshot(string fullPath, string snapshotId)
        {
            if (string.IsNullOrWhiteSpace(fullPath) || string.IsNullOrWhiteSpace(snapshotId))
                return false;

            FileSnapshotManifest manifest = LoadOrCreateManifest(fullPath);
            FileSnapshotEntry entry = manifest.Entries.FirstOrDefault(e => e.Id == snapshotId);
            if (entry == null)
                return false;

            if (!string.IsNullOrWhiteSpace(entry.StoredFileName))
            {
                string snapFile = Path.Combine(GetFileDir(fullPath), entry.StoredFileName);
                try
                {
                    if (File.Exists(snapFile))
                    {
                        ClearReadOnlyIfNeeded(snapFile);
                        File.Delete(snapFile);
                    }
                }
                catch
                {
                   
                }
            }

            manifest.Entries.RemoveAll(e => e.Id == snapshotId);
            SaveManifest(fullPath, manifest);
            return true;
        }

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

        public async Task<List<FileSnapshotEntry>> GetSvnRevisionSnapshotsAsync(
    string workingDir,
    string fullPath,
    int limit = 15,
    CancellationToken token = default)
        {
            var result = new List<FileSnapshotEntry>();
            if (string.IsNullOrWhiteSpace(workingDir) || string.IsNullOrWhiteSpace(fullPath))
                return result;

            string relPath = fullPath.Replace('\\', '/');
            string cleanRoot = workingDir.Replace('\\', '/').TrimEnd('/');
            if (relPath.StartsWith(cleanRoot + "/", StringComparison.OrdinalIgnoreCase))
                relPath = relPath.Substring(cleanRoot.Length + 1);

            string xml = await SvnRunner.RunAsync(
                $"log --xml -l {Math.Clamp(limit, 1, 100)} \"{relPath}\"",
                workingDir,
                token: token).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(xml))
                return result;

            var doc = new System.Xml.XmlDocument();
            doc.LoadXml(xml);

            var logEntries = doc.SelectNodes("//logentry");
            if (logEntries == null)
                return result;

            string fileName = Path.GetFileName(fullPath);
            foreach (System.Xml.XmlNode node in logEntries)
            {
                string rev = node.Attributes?["revision"]?.Value ?? string.Empty;
                if (string.IsNullOrEmpty(rev)) continue;

                string author = node.SelectSingleNode("author")?.InnerText ?? string.Empty;
                string dateRaw = node.SelectSingleNode("date")?.InnerText ?? string.Empty;
                string msg = (node.SelectSingleNode("msg")?.InnerText ?? string.Empty).Trim();
                if (msg.Length > 80) msg = msg.Substring(0, 80) + "...";

                string formattedDate = DateTime.TryParse(dateRaw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal, out var dt)
                    ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : dateRaw;

                result.Add(new FileSnapshotEntry
                {
                    Id = $"svn_r{rev}",
                    Source = SnapshotSource.SvnRevision,
                    Revision = rev,
                    Author = author,
                    TargetFullPath = fullPath,
                    OriginalFileName = fileName,
                    StoredFileName = string.Empty,
                    CreatedAtIso = formattedDate,
                    Description = string.IsNullOrWhiteSpace(msg)
                        ? $"SVN r{rev} ({author})"
                        : $"SVN r{rev} · {author}: {msg}",
                    SizeBytes = -1 // nieznany bez pobrania treści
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
            string tempDir = Path.Combine(_rootDir, "_svn_rev_cache");
            Directory.CreateDirectory(tempDir);

            string safeName = SanitizeFileNameWithoutExt(Path.GetFileNameWithoutExtension(fullPath));
            string ext = SanitizeExtension(Path.GetExtension(fullPath));
            string outFile = Path.Combine(tempDir, $"{safeName}_r{revision}{ext}");

            string content = await SvnRunner.RunAsync(
                $"cat -r {revision} \"{fullPath}\"",
                workingDir,
                token: token).ConfigureAwait(false);

            await File.WriteAllTextAsync(outFile, content ?? string.Empty, new UTF8Encoding(false), token)
                .ConfigureAwait(false);

            return outFile;
        }
    }
}
