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
        //
        //  WAŻNE: gdy projects.json jest uszkodzony i .bak też nie działa,
        //  te metody RZUCAJĄ InvalidDataException zamiast zwracać pustą
        //  listę. Pusta lista + zapis = nadpisanie wszystkich projektów
        //  jednym wpisem i utrata dobrego .bak przez File.Replace.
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
                List<SVNProject> projects = LoadFromStrict(path);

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
                    string name = Path.GetFileName(normalized.TrimEnd('/'));
                    project = new SVNProject
                    {
                        workingDir = normalized,
                        projectName = string.IsNullOrEmpty(name) ? normalized : name,
                        lastOpened = DateTime.UtcNow
                    };
                    projects.Add(project);
                }

                mutate?.Invoke(project, created);

                if (string.IsNullOrWhiteSpace(project.workingDir))
                    project.workingDir = normalized;

                ThrowIfDuplicateDir(projects, project);
                SaveTo(path, projects);
                return project;
            }
        }

        /// <summary>
        /// Atomowo mutuj ISTNIEJĄCY projekt (bez tworzenia).
        /// Zwraca false, gdy nie znaleziono — caller MUSI to sprawdzić,
        /// inaczej zapis po cichu znika (tak gubiły się path settings).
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
                List<SVNProject> projects = LoadFromStrict(path);

                SVNProject existing = FindByDir(projects, normalized);
                if (existing == null)
                    return false;

                mutate(existing);

                if (string.IsNullOrWhiteSpace(existing.workingDir))
                    existing.workingDir = normalized;

                ThrowIfDuplicateDir(projects, existing);
                SaveTo(path, projects);
                return true;
            }
        }

        // ===================================================================
        //  BASIC API
        // ===================================================================

        /// <summary>
        /// false = projects.json istnieje, ale nie da się go odczytać
        /// ani z .bak. Caller nie może wtedy traktować wyniku jak
        /// "brak projektów" i zapisywać defaultów.
        /// </summary>
        public static bool TryLoadProjects(out List<SVNProject> projects, out string error)
        {
            lock (_fileLock)
            {
                try
                {
                    projects = LoadFromStrict(FilePath);
                    error = null;
                    return true;
                }
                catch (Exception ex)
                {
                    projects = null;
                    error = ex.Message;
                    return false;
                }
            }
        }

        public static List<SVNProject> LoadProjects()
        {
            // Kompatybilność dla starych callerów UI: uszkodzony plik
            // daje pustą listę, ale zapis przez API powyżej jest wtedy
            // zablokowany wyjątkiem, więc nic nie zostanie nadpisane.
            if (TryLoadProjects(out List<SVNProject> projects, out string error))
                return projects;

            LogWarningSafe($"[ProjectSettings] {error}");
            return new List<SVNProject>();
        }

        public static void SaveProjects(List<SVNProject> projects)
        {
            lock (_fileLock)
            {
                string path = FilePath;

                // Nie pozwól nadpisać uszkodzonego pliku listą z pamięci.
                LoadFromStrict(path);

                List<SVNProject> sanitized = SanitizeList(projects);
                SaveTo(path, sanitized);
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
                List<SVNProject> projects = LoadFromStrict(path);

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

        private static List<SVNProject> LoadFromStrict(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException("Project settings path is empty.");

            string bakPath = path + ".bak";
            bool primaryExists = File.Exists(path);
            bool bakExists = File.Exists(bakPath);

            if (primaryExists && TryReadAndParse(path, out List<SVNProject> primary))
                return primary;

            if (bakExists && TryReadAndParse(bakPath, out List<SVNProject> backup))
            {
                if (primaryExists)
                {
                    LogWarningSafe(
                        $"[ProjectSettings] Corrupted projects.json, recovered from backup: {bakPath}");
                }

                return backup;
            }

            if (!primaryExists && !bakExists)
                return new List<SVNProject>();

            throw new InvalidDataException(
                $"projects.json is corrupted and no readable backup exists " +
                $"({path}). Fix or remove the file manually; refusing to " +
                "overwrite it with an empty project list.");
        }

        private static bool TryReadAndParse(string filePath, out List<SVNProject> projects)
        {
            projects = null;
            try
            {
                string json = File.ReadAllText(filePath, Utf8NoBom);

                // Pusty plik to urwany zapis, nie "zero projektów":
                // SaveTo zawsze pisze {"projects":[...]}. Traktowanie
                // pustego jako pustej listy pomijało recovery z .bak,
                // a następny zapis podmieniał dobry .bak pustym plikiem.
                if (string.IsNullOrWhiteSpace(json))
                    return false;

                var wrapper = JsonUtility.FromJson<SVNProjectList>(json);

                if (wrapper == null || wrapper.projects == null)
                    return false;

                projects = SanitizeList(wrapper.projects);
                return true;
            }
            catch
            {
                projects = null;
                return false;
            }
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
                    if (!TryReadAndParse(path, out _))
                    {
                        // Primary jest uszkodzony (dane przyszły z .bak):
                        // nie rób z niego nowego .bak przez File.Replace,
                        // bo stracisz jedyną dobrą kopię.
                        File.Copy(tmpPath, path, overwrite: true);
                        TryDeleteFile(tmpPath);
                    }
                    else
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
            var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < source.Count; i++)
            {
                SVNProject item = source[i];
                if (item == null)
                    continue;

                // Duplikaty workingDir: FindByDir bierze pierwszy,
                // UI może pokazywać drugi i ustawienia "znikają".
                string normalized = NormalizeDir(item.workingDir);

                if (normalized.Length > 0 && !seenDirs.Add(normalized))
                    continue;

                result.Add(item);
            }

            return result;
        }

        private static void ThrowIfDuplicateDir(List<SVNProject> projects, SVNProject changed)
        {
            string normalized = NormalizeDir(changed.workingDir);
            if (normalized.Length == 0)
                return;

            for (int i = 0; i < projects.Count; i++)
            {
                SVNProject other = projects[i];

                if (other == null || ReferenceEquals(other, changed))
                    continue;

                if (string.Equals(
                        NormalizeDir(other.workingDir),
                        normalized,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Another project already uses workingDir '{other.workingDir}'.");
                }
            }
        }

        private static string NormalizeDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return string.Empty;

            string normalized = dir.Trim().Replace('\\', '/');

            // UNC: zachowaj wiodące "//", resztę duplikatów zwiń.
            bool unc = normalized.StartsWith("//", StringComparison.Ordinal);
            string body = unc ? normalized.Substring(2) : normalized;

            while (body.Contains("//"))
                body = body.Replace("//", "/");

            normalized = unc ? "//" + body : body;
            normalized = normalized.TrimEnd('/');

            // "E:" i "E:/" to ten sam katalog; "/" zostaje "/".
            if (normalized.Length == 2 && normalized[1] == ':')
                return normalized + "/";

            return normalized.Length == 0 ? "/" : normalized;
        }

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
            try { SVNLogBridge.LogLine($"<color={SVNColors.Warning}>{message}</color>"); }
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
