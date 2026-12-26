using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace SVN.Core
{
    [Serializable]
    public sealed class FileSnapshotEntry
    {
        public string Id;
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

        public void RestoreSnapshot(string fullPath, string snapshotId, bool backupCurrentFirst = true)
        {
            var manifest = LoadOrCreateManifest(fullPath);
            var entry = manifest.Entries.FirstOrDefault(e => e.Id == snapshotId);
            if (entry == null)
                throw new InvalidOperationException($"Snapshot '{snapshotId}' not found.");

            string sourceFile = Path.Combine(GetFileDir(fullPath), entry.StoredFileName);
            if (!File.Exists(sourceFile))
                throw new FileNotFoundException("Snapshot payload missing.", sourceFile);

            if (backupCurrentFirst && File.Exists(fullPath))
                CreateSnapshot(fullPath, $"Auto-backup before restore ({entry.CreatedAtIso})");

            string targetDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            ClearReadOnlyIfNeeded(fullPath);
            File.Copy(sourceFile, fullPath, overwrite: true);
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

    }
}
