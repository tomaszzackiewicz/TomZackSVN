using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace SVN.Core
{
    public static class ProjectSettings
    {
        private static string FilePath => Path.Combine(SVNPrefs.PersistentDataPath, "projects.json");

        private static readonly object _fileLock = new();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        // ===================================================================
        //  ATOMIC HIGH-LEVEL API (S1) — używać zamiast Load→modify→Save!
        //  Cały read-modify-write pod JEDNYM lockiem — koniec lost-update
        //  między modułami (checkout/terminal/load/manager/settings/panel).
        // ===================================================================

        /// <summary>
        /// Atomowo: znajdź projekt po workingDir lub utwórz nowy, potem mutuj.
        /// mutate dostaje (projekt, czyUtworzony). Bezpieczne z dowolnego wątku.
        /// </summary>
        public static SVNProject AddOrUpdateProject(string workingDir, Action<SVNProject, bool> mutate = null)
        {
            string normalized = NormalizeDir(workingDir);
            if (string.IsNullOrEmpty(normalized))
                return null;

            lock (_fileLock)
            {
                string path = FilePath;
                List<SVNProject> projects = LoadFrom(path);

                SVNProject existing = FindByDir(projects, normalized);
                bool created = false;
                SVNProject project;

                if (existing != null)
                {
                    project = existing;
                    if (string.IsNullOrWhiteSpace(project.workingDir))
                        project.workingDir = normalized;
                }
                else
                {
                    created = true;
                    project = new SVNProject
                    {
                        workingDir = normalized,
                        projectName = Path.GetFileName(normalized),
                        lastOpened = DateTime.UtcNow
                    };
                    projects.Add(project);
                }

                mutate?.Invoke(project, created);

                if (string.IsNullOrWhiteSpace(project.workingDir))
                    project.workingDir = normalized;

                SaveTo(path, projects);
                return project;
            }
        }

        /// <summary>
        /// Atomowo mutuj ISTNIEJĄCY projekt (bez tworzenia). Zwraca false, gdy nie znaleziono.
        /// </summary>
        public static bool UpdateProject(string workingDir, Action<SVNProject> mutate)
        {
            if (mutate == null || string.IsNullOrWhiteSpace(workingDir))
                return false;

            string normalized = NormalizeDir(workingDir);
            if (string.IsNullOrEmpty(normalized))
                return false;

            lock (_fileLock)
            {
                string path = FilePath;
                List<SVNProject> projects = LoadFrom(path);

                SVNProject existing = FindByDir(projects, normalized);
                if (existing == null)
                    return false;

                mutate(existing);
                SaveTo(path, projects);
                return true;
            }
        }

        // ===================================================================
        //  BASIC API — semantyka bez zmian (dla pozostałych callerów)
        // ===================================================================

        public static void SaveProjects(List<SVNProject> projects)
        {
            lock (_fileLock)
            {
                string path = FilePath;
                List<SVNProject> sanitized = SanitizeList(projects);
                SaveTo(path, sanitized);
            }
        }

        public static List<SVNProject> LoadProjects()
        {
            lock (_fileLock)
            {
                return LoadFrom(FilePath);
            }
        }

        public static void DeleteProject(string workingDir)
        {
            string normalized = NormalizeDir(workingDir);
            if (string.IsNullOrEmpty(normalized))
                return;

            lock (_fileLock)
            {
                string path = FilePath;
                List<SVNProject> projects = LoadFrom(path);

                int removed = projects.RemoveAll(p =>
                    p != null &&
                    string.Equals(NormalizeDir(p.workingDir), normalized, StringComparison.OrdinalIgnoreCase));

                if (removed > 0)
                    SaveTo(path, projects);
            }
        }

        // ===================================================================
        //  Internals — lock trzymany przez wywołującego (Monitor reentrant).
        // ===================================================================

        private static List<SVNProject> LoadFrom(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new List<SVNProject>();

            string bakPath = path + ".bak";

            if (File.Exists(path))
            {
                if (TryReadAndParse(path, out List<SVNProject> primary))
                    return primary;

                LogWarningSafe($"[ProjectSettings] Corrupted projects.json, attempting backup recovery: {bakPath}");
                if (File.Exists(bakPath) && TryReadAndParse(bakPath, out List<SVNProject> backupFromCorrupt))
                    return backupFromCorrupt;

                return new List<SVNProject>();
            }

            if (File.Exists(bakPath) && TryReadAndParse(bakPath, out List<SVNProject> backup))
                return backup;

            return new List<SVNProject>();
        }

        private static bool TryReadAndParse(string filePath, out List<SVNProject> projects)
        {
            projects = null;
            try
            {
                string json = File.ReadAllText(filePath, Utf8NoBom);
                if (string.IsNullOrWhiteSpace(json))
                {
                    projects = new List<SVNProject>();
                    return true;
                }

                projects = Parse(json);
                return true;
            }
            catch
            {
                projects = null;
                return false;
            }
        }

        private static List<SVNProject> Parse(string json)
        {
            var wrapper = JsonUtility.FromJson<SVNProjectList>(json);
            return SanitizeList(wrapper?.projects);
        }

        private static void SaveTo(string path, List<SVNProject> projects)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("Project settings path is empty.", nameof(path));

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            List<SVNProject> sanitized = SanitizeList(projects);
            string json = JsonUtility.ToJson(new SVNProjectList { projects = sanitized }, true);

            string tmpPath = path + ".tmp." + Guid.NewGuid().ToString("N");
            string bakPath = path + ".bak";

            try
            {
                File.WriteAllText(tmpPath, json, Utf8NoBom);

                if (File.Exists(path))
                {
                    try
                    {
                        File.Replace(tmpPath, path, bakPath, ignoreMetadataErrors: true);
                    }
                    catch (IOException)
                    {
                        // Fallback gdy File.Replace nie może wykonać atomowej zamiany (np. blokada/wolumen).
                        File.Copy(path, bakPath, overwrite: true);
                        File.Copy(tmpPath, path, overwrite: true);
                        TryDeleteFile(tmpPath);
                    }
                }
                else
                {
                    File.Move(tmpPath, path);
                }
            }
            catch (Exception ex)
            {
                TryDeleteFile(tmpPath);
                LogWarningSafe($"[ProjectSettings] Failed to save projects.json: {ex.Message}");
                throw;
            }
        }

        private static List<SVNProject> SanitizeList(List<SVNProject> source)
        {
            if (source == null || source.Count == 0)
                return new List<SVNProject>();

            var result = new List<SVNProject>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                SVNProject item = source[i];
                if (item != null)
                    result.Add(item);
            }
            return result;
        }

        private static string NormalizeDir(string dir) =>
            string.IsNullOrWhiteSpace(dir)
                ? string.Empty
                : dir.Replace('\\', '/').Trim().TrimEnd('/');

        private static SVNProject FindByDir(List<SVNProject> projects, string normalizedDir)
        {
            if (projects == null || string.IsNullOrWhiteSpace(normalizedDir))
                return null;

            for (int i = 0; i < projects.Count; i++)
            {
                SVNProject p = projects[i];
                if (p != null && string.Equals(NormalizeDir(p.workingDir), normalizedDir, StringComparison.OrdinalIgnoreCase))
                    return p;
            }

            return null;
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private static void LogWarningSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogLine($"<color=#FFAA00>{message}</color>"); }
            catch { }
        }

        // Prywatna zagnieżdżona wersja wrappera — legalnie współistnieje z publiczną
        // SVNProjectList z SVNProject.cs (zasłanianie w zakresie klasy).
        [Serializable]
        private class SVNProjectList
        {
            public List<SVNProject> projects;
        }
    }
}
