using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    [Serializable]
    public class SvnPathSettings
    {
        public string RepoRootUrl = "";
        public bool AutoDetectRepoRoot = true;
        public string LayoutRoot = "";
        public string TrunkPath = "trunk";
        public string BranchesPath = "branches";
        public string TagsPath = "tags";
        // Additional branch/tag root patterns, separated by ';' or
        // newlines, e.g. "branches/feature/*; hotfixes/*".
        // The classic BranchesPath/* and TagsPath/* are always implied.
        public string AdditionalBranchPatterns = "";
        public string AdditionalTagPatterns = "";
        public string WcAnchorLocalPath = "";
        public string MergeSourcePath = "";

        public string LayoutRootNorm => NormalizeLayoutPath(LayoutRoot, string.Empty);
        public string TrunkRepoPath => Join(LayoutRootNorm, Def(TrunkPath, "trunk"));
        public string BranchesRepoPath => Join(LayoutRootNorm, Def(BranchesPath, "branches"));
        public string TagsRepoPath => Join(LayoutRootNorm, Def(TagsPath, "tags"));

        public string TrunkUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, TrunkRepoPath);
        public string BranchesUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, BranchesRepoPath);
        public string TagsUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, TagsRepoPath);

        private static readonly StringComparison PathComparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

        private static readonly StringComparer PathComparer = Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

        private static readonly object CacheLock = new object();

        private static readonly Dictionary<string, SvnPathSettings> Cache =
            new Dictionary<string, SvnPathSettings>(PathComparer);

        private static readonly Dictionary<string, long> CacheGenerations =
            new Dictionary<string, long>(PathComparer);

        private const string SessionKey = "";

        private bool _loadedFromCache;
        private long _cacheGeneration;
        private bool _loadedFromProject;
        private bool _loadFailed;

        public bool LoadedFromProject => _loadedFromProject;
        public bool LoadFailed => _loadFailed;

        public static void InvalidateCache()
        {
            lock (CacheLock)
            {
                Cache.Clear();
                ValidatedAnchors.Clear();

                foreach (string key in CacheGenerations.Keys.ToList())
                    CacheGenerations[key]++;
            }
        }

        private static readonly Dictionary<string, DateTime> ValidatedAnchors =
            new Dictionary<string, DateTime>(PathComparer);

        private static readonly HashSet<string> AnchorSaveWarningKeys = new HashSet<string>(PathComparer);

        public static SvnPathSettings Load() => LoadFor(SVNManager.Instance?.WorkingDir);

        public void Save() => SaveFor(SVNManager.Instance?.WorkingDir);

        public void SaveFor(string workingDir) => SaveForCore(workingDir);

        private bool SaveForCore(string workingDir)
        {
            NormalizeSettingsFields();

            string key = Norm(workingDir);

            if (key.Length == 0)
            {
                _loadedFromProject = false;
                _loadFailed = false;
                SetCacheAndStamp(SessionKey, incrementGeneration: true);
                return false;
            }

            string anchor = NormalizeAnchorValue(WcAnchorLocalPath);
            WcAnchorLocalPath = anchor;

            // Backup anchor outside ProjectSettings. PlayerPrefs is
            // main-thread only, so persist it through the dispatcher.
            PersistAnchorBackup(key, anchor);

            try
            {
                bool found = TryFindProject(key, out SVNProject project, out bool loadFailed);

                if (loadFailed)
                {
                    // Do not cache unsaved settings as if they were
                    // persisted, and do not overwrite a corrupted
                    // projects.json with defaults.
                    _loadFailed = true;
                    SVNLogBridge.LogLine("<color=" + SVNColors.Error + ">[Paths]</color> Failed to read " +
                        "ProjectSettings; settings were not saved.");
                    return false;
                }

                bool saved;

                if (found && project != null)
                {
                    // UpdateProject must get the exact stored workingDir,
                    // not our normalized key (slashes / trailing slash).
                    // It returns false when the entry vanished meanwhile;
                    // it never creates one.
                    saved = ProjectSettings.UpdateProject(project.workingDir, WriteTo);

                    if (!saved)
                    {
                        ProjectSettings.AddOrUpdateProject(
                            workingDir, (p, created) => WriteTo(p));
                        saved = true;
                    }
                }
                else
                {
                    // No project entry yet: create it, otherwise path
                    // settings (including patterns) silently vanish.
                    ProjectSettings.AddOrUpdateProject(
                        workingDir, (p, created) => WriteTo(p));
                    saved = true;
                }

                if (!saved)
                    return false;

                _loadedFromProject = true;
                _loadFailed = false;
                SetCacheAndStamp(key, incrementGeneration: true);

                if (anchor.Length > 0)
                {
                    bool reloadedFound = TryFindProject(key, out SVNProject reloaded, out bool reloadFailed);

                    string savedAnchor = reloadedFound && reloaded != null
                        ? NormalizeAnchorValue(reloaded.wcAnchorLocalPath)
                        : string.Empty;

                    if (!reloadFailed &&
                        !string.Equals(savedAnchor, anchor, StringComparison.Ordinal) &&
                        TryAddAnchorSaveWarning(key))
                    {
                        SVNLogBridge.LogLine("<color=" + SVNColors.Warning + ">[Paths]</color> WC anchor '" + anchor +
                            "' was not persisted to ProjectSettings. " +
                            "Kept in PlayerPrefs backup.");
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                _loadFailed = true;
                SVNLogBridge.LogLine(
                    $"<color={SVNColors.Error}>[Paths]</color> Failed to save to ProjectSettings: {ex.Message}");
                return false;
            }
        }

        private bool TrySaveForIfCurrent(string workingDir)
        {
            string key = Norm(workingDir);

            if (_loadedFromCache && key.Length > 0)
            {
                lock (CacheLock)
                {
                    if (GetCacheGenerationLocked(key) != _cacheGeneration)
                    {
                        SVNLogBridge.LogLine("<color=" + SVNColors.Warning + ">[Paths]</color> Settings changed " +
                            "during the operation; stale settings were not saved.");
                        return false;
                    }
                }
            }

            return SaveForCore(workingDir);
        }

        private void NormalizeSettingsFields()
        {
            RepoRootUrl = TrimUrl(RepoRootUrl);
            AdditionalBranchPatterns = NormalizePatternList(AdditionalBranchPatterns);
            AdditionalTagPatterns = NormalizePatternList(AdditionalTagPatterns);
            LayoutRoot = NormalizeLayoutPath(LayoutRoot, string.Empty);
            TrunkPath = Def(TrunkPath, "trunk");
            BranchesPath = Def(BranchesPath, "branches");
            TagsPath = Def(TagsPath, "tags");
            WcAnchorLocalPath = NormalizeAnchorValue(WcAnchorLocalPath);
            MergeSourcePath = (MergeSourcePath ?? string.Empty).Trim();
        }

        private static string NormalizeAnchorValue(string value)
        {
            return (value ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
        }

        private static string TrimUrl(string url)
        {
            string result = (url ?? string.Empty).Trim();

            while (result.EndsWith("/", StringComparison.Ordinal) &&
                   !result.EndsWith("://", StringComparison.Ordinal))
            {
                result = result.Substring(0, result.Length - 1);
            }

            return result;
        }

        private static string NormalizePatternList(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (string part in value.Split(
                         new[] { ';', '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                string pattern = part.Trim().Replace('\\', '/').Trim('/');

                if (pattern.Length > 0 && seen.Add(pattern))
                    result.Add(pattern);
            }

            return string.Join("; ", result);
        }

        private static bool TryAddAnchorSaveWarning(string key)
        {
            lock (CacheLock)
                return AnchorSaveWarningKeys.Add(key);
        }

        private static long GetCacheGenerationLocked(string key)
        {
            return CacheGenerations.TryGetValue(key, out long generation)
                ? generation
                : 0;
        }

        private void SetCacheAndStamp(string key, bool incrementGeneration)
        {
            lock (CacheLock)
            {
                long generation = GetCacheGenerationLocked(key);

                if (incrementGeneration)
                    generation++;

                CacheGenerations[key] = generation;
                _cacheGeneration = generation;
                _loadedFromCache = true;
                Cache[key] = Clone();
            }
        }

        private bool TrySetCacheIfAbsent(string key, out SvnPathSettings cached)
        {
            lock (CacheLock)
            {
                if (Cache.TryGetValue(key, out cached))
                    return false;

                _cacheGeneration = GetCacheGenerationLocked(key);
                _loadedFromCache = true;
                Cache[key] = Clone();
                cached = null;
                return true;
            }
        }

        private void RefreshFromCacheIfStale(string workingDir)
        {
            if (!_loadedFromCache)
                return;

            string key = Norm(workingDir);
            if (key.Length == 0)
                return;

            lock (CacheLock)
            {
                long generation = GetCacheGenerationLocked(key);

                if (generation == _cacheGeneration || !Cache.TryGetValue(key, out SvnPathSettings cached))
                {
                    return;
                }

                CopySettingsFrom(cached);
                _cacheGeneration = generation;
            }
        }

        private void CopySettingsFrom(SvnPathSettings other)
        {
            RepoRootUrl = other.RepoRootUrl;
            AutoDetectRepoRoot = other.AutoDetectRepoRoot;
            LayoutRoot = other.LayoutRoot;
            TrunkPath = other.TrunkPath;
            BranchesPath = other.BranchesPath;
            TagsPath = other.TagsPath;
            AdditionalBranchPatterns = other.AdditionalBranchPatterns;
            AdditionalTagPatterns = other.AdditionalTagPatterns;
            WcAnchorLocalPath = other.WcAnchorLocalPath;
            MergeSourcePath = other.MergeSourcePath;
            _loadedFromProject = other._loadedFromProject;
            _loadFailed = other._loadFailed;
        }

        private static void PersistAnchorBackup(string key, string anchor)
        {
            try
            {
                UnityMainThreadDispatcher.Enqueue(() => PersistAnchorBackupNow(key, anchor));
            }
            catch
            {
                PersistAnchorBackupNow(key, anchor);
            }
        }

        private static void PersistAnchorBackupNow(string key, string anchor)
        {
            try
            {
                if (anchor.Length > 0)
                    PlayerPrefs.SetString(AnchorPrefsKey(key), anchor);
                else
                    PlayerPrefs.DeleteKey(AnchorPrefsKey(key));

                PlayerPrefs.DeleteKey(LegacyAnchorPrefsKey(key));
                PlayerPrefs.Save();
            }
            catch (Exception ex)
            {
                if (TryAddAnchorSaveWarning("prefs|" + key))
                {
                    SVNLogBridge.LogLine("<color=" + SVNColors.Warning + ">[Paths]</color> Failed to save WC anchor " +
                        "backup to PlayerPrefs: " + ex.Message);
                }
            }
        }

        public void ReadFrom(SVNProject p)
        {
            if (p == null) return;

            RepoRootUrl = TrimUrl(p.repoRootUrl);
            AdditionalBranchPatterns = NormalizePatternList(p.additionalBranchPatterns);
            AdditionalTagPatterns = NormalizePatternList(p.additionalTagPatterns);
            AutoDetectRepoRoot = p.autoDetectRepoRoot;
            LayoutRoot = NormalizeLayoutPath(p.layoutRoot, string.Empty);
            TrunkPath = Def(p.trunkPath, "trunk");
            BranchesPath = Def(p.branchesPath, "branches");
            TagsPath = Def(p.tagsPath, "tags");
            WcAnchorLocalPath = NormalizeAnchorValue(p.wcAnchorLocalPath);
            MergeSourcePath = (p.mergeSourcePath ?? string.Empty).Trim();
        }

        public void WriteTo(SVNProject p)
        {
            if (p == null) return;

            p.repoRootUrl = TrimUrl(RepoRootUrl);
            p.additionalBranchPatterns = NormalizePatternList(AdditionalBranchPatterns);
            p.additionalTagPatterns = NormalizePatternList(AdditionalTagPatterns);
            p.autoDetectRepoRoot = AutoDetectRepoRoot;
            p.layoutRoot = LayoutRootNorm;
            p.trunkPath = Def(TrunkPath, "trunk");
            p.branchesPath = Def(BranchesPath, "branches");
            p.tagsPath = Def(TagsPath, "tags");
            p.wcAnchorLocalPath = NormalizeAnchorValue(WcAnchorLocalPath);
            p.mergeSourcePath = (MergeSourcePath ?? string.Empty).Trim();
        }

        public SvnPathSettings Clone() => (SvnPathSettings)MemberwiseClone();

        public string GetOperationDir(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                throw new SvnPathException("WorkingDir is empty - load a project first.");

            string rootFull = FullDirectoryPath(workingDir);
            string anchor = NormalizeSavedAnchor(rootFull, WcAnchorLocalPath);

            if (anchor == null)
            {
                throw new SvnPathException("WC anchor is invalid or points outside the working copy: " +
                    WcAnchorLocalPath);
            }

            if (anchor.Length == 0)
                return rootFull.Replace('\\', '/');

            string full = CombineUnderWorkingDir(rootFull, anchor);

            if (full == null)
                throw new SvnPathException("WC anchor points outside the working copy.");

            if (!Directory.Exists(full))
                throw new SvnPathException($"WC anchor does not exist: {anchor}");

            if (!HasSvnMetadata(full, rootFull))
                throw new SvnPathException("Neither anchor nor root is an SVN working copy.");

            return full.Replace('\\', '/');
        }

        private static bool HasSvnMetadata(string dirFull, string rootFull)
        {
            string current = FullDirectoryPath(dirFull);
            string root = FullDirectoryPath(rootFull);

            while (true)
            {
                if (Directory.Exists(Path.Combine(current, ".svn")))
                    return true;

                if (string.Equals(current, root, PathComparison))
                    return false;

                string parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, PathComparison))
                {
                    return false;
                }

                current = FullDirectoryPath(parent);
            }
        }

        private static bool TryFindProject(string normalizedWorkingDir, out SVNProject project, out bool loadFailed)
        {
            project = null;
            loadFailed = false;

            if (normalizedWorkingDir.Length == 0)
                return false;

            try
            {
                if (!ProjectSettings.TryLoadProjects(
                        out List<SVNProject> projects, out string loadError))
                {
                    loadFailed = true;
                    return false;
                }

                project = projects?.Find(p => !string.IsNullOrEmpty(p.workingDir) && string.Equals(
                        Norm(p.workingDir), normalizedWorkingDir, PathComparison));

                return project != null;
            }
            catch
            {
                loadFailed = true;
                return false;
            }
        }

        public static async Task<SvnPathSettings> LoadForAsync(string workingDir, CancellationToken token = default)
        {
            SvnPathSettings settings = LoadFor(workingDir);
            bool autoDetected = false;

            // First-time layout/repo detection only. Guessed values are
            // not saved until ResolveOperationDirAsync validates them.
            if (string.IsNullOrWhiteSpace(settings.WcAnchorLocalPath) &&
                string.IsNullOrWhiteSpace(settings.RepoRootUrl))
            {
                autoDetected = await AutoDetectSettingsAsync(settings, workingDir, token).ConfigureAwait(false);
            }

            try
            {
                // Every async load re-checks the anchor against the real WC.
                // Empty/stale/container anchor cannot override detection.
                await settings.ResolveOperationDirAsync(workingDir, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (SvnPathException)
            {
                // Settings UI / Detect may still need the settings object even
                // when no operation root exists yet. Do not cache guessed or
                // partially mutated settings. Operations must call
                // ResolveOperationDirAsync themselves and surface this error.
                return settings;
            }

            if (settings._loadFailed)
            {
                // Corrupted/unreadable projects.json: keep the object
                // usable for this call, but never cache defaults over
                // the real settings.
                return settings;
            }

            if (autoDetected)
                settings.TrySaveForIfCurrent(workingDir);
            else
                settings.SetCacheAndStamp(Norm(workingDir), incrementGeneration: false);

            return settings;
        }

        // Keep synchronous version for compatibility
        public static SvnPathSettings LoadFor(string workingDir)
        {
            string key = Norm(workingDir);

            lock (CacheLock)
            {
                if (Cache.TryGetValue(key, out SvnPathSettings cached))
                    return cached.Clone();
            }

            SvnPathSettings settings = new SvnPathSettings();
            bool found = TryFindProject(key, out SVNProject project, out bool loadFailed);

            settings._loadedFromProject = found && project != null;
            settings._loadFailed = loadFailed;

            if (found && project != null)
                settings.ReadFrom(project);

            if (!loadFailed)
                ApplySavedAnchorFallback(settings, key);

            if (loadFailed)
            {
                // Do not cache defaults over real settings after a read
                // error; the next load should retry ProjectSettings.
                return settings;
            }

            if (!settings.TrySetCacheIfAbsent(key, out SvnPathSettings raced))
                return raced.Clone();

            return settings;
        }

        private static string AnchorPrefsKey(string normalizedWorkingDir)
        {
            string key = normalizedWorkingDir ?? string.Empty;

            if (Path.DirectorySeparatorChar == '\\')
                key = key.ToLowerInvariant();

            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
                var result = new StringBuilder("SVN_WcAnchor_", 13 + hash.Length * 2);

                foreach (byte b in hash)
                    result.Append(b.ToString("x2"));

                return result.ToString();
            }
        }

        private static string LegacyAnchorPrefsKey(string normalizedWorkingDir)
        {
            return "SVN_WcAnchor_" + (normalizedWorkingDir ?? string.Empty).ToLowerInvariant();
        }

        private static void ApplySavedAnchorFallback(SvnPathSettings settings, string normalizedWorkingDir)
        {
            if (settings == null || normalizedWorkingDir.Length == 0 ||
                !string.IsNullOrWhiteSpace(settings.WcAnchorLocalPath))
            {
                return;
            }

            try
            {
                string saved = PlayerPrefs.GetString(AnchorPrefsKey(normalizedWorkingDir), string.Empty);

                if (string.IsNullOrWhiteSpace(saved))
                {
                    saved = PlayerPrefs.GetString(LegacyAnchorPrefsKey(normalizedWorkingDir), string.Empty);
                }

                if (!string.IsNullOrWhiteSpace(saved))
                    settings.WcAnchorLocalPath = NormalizeAnchorValue(saved);
            }
            catch
            {
                // PlayerPrefs is main-thread only. The ProjectSettings
                // anchor and auto-anchor remain available.
            }
        }

        private static readonly SemaphoreSlim AutoAnchorGate = new SemaphoreSlim(1, 1);

        private sealed class AutoAnchorCandidate
        {
            public string Anchor;
            public string Dir;
            public int Priority; // 0 = local trunk folder, 1 = branch, 2 = tag
            public SvnWcInfo Info;
        }

        public async Task<string> ResolveOperationDirAsync(string workingDir, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                throw new SvnPathException("WorkingDir is empty - load a project first.");

            token.ThrowIfCancellationRequested();
            RefreshFromCacheIfStale(workingDir);
            NormalizeSettingsFields();

            // Fast path: anchor validated against the WC in the last
            // 30 s. Bar refresh / LoadForAsync no longer runs two
            // 'svn info' calls every time. Operations still read
            // svn info themselves and reject a container.
            string validatedKey = ValidatedAnchorKey(workingDir);
            bool validated;

            lock (CacheLock)
            {
                validated = ValidatedAnchors.TryGetValue(validatedKey, out DateTime until) &&
                    until > DateTime.UtcNow;
            }

            if (validated)
            {
                try
                {
                    return GetOperationDir(workingDir);
                }
                catch (SvnPathException)
                {
                    lock (CacheLock)
                        ValidatedAnchors.Remove(validatedKey);
                }
            }

            await AutoAnchorGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                RefreshFromCacheIfStale(workingDir);
                NormalizeSettingsFields();

                string opDir = await ResolveOperationDirLockedAsync(workingDir, token).ConfigureAwait(false);

                lock (CacheLock)
                {
                    ValidatedAnchors[ValidatedAnchorKey(workingDir)] = DateTime.UtcNow.AddSeconds(30);
                }

                return opDir;
            }
            finally
            {
                AutoAnchorGate.Release();
            }
        }

        private string ValidatedAnchorKey(string workingDir)
        {
            return Norm(workingDir) + "|" + NormalizeAnchorValue(WcAnchorLocalPath) + "|" +
                   SvnLayoutResolver.GetLayoutSignature(this) + "|" + TrimUrl(RepoRootUrl);
        }

        /// <summary>
        /// Remember the local folder an operation just used (for example after
        /// a successful branch switch) as the anchor for this project.
        /// </summary>
        public async Task RememberAnchorAsync(string workingDir, string operationDir,
            CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir) || string.IsNullOrWhiteSpace(operationDir))
            {
                return;
            }

            await AutoAnchorGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                RefreshFromCacheIfStale(workingDir);
                NormalizeSettingsFields();

                string rootFull = FullDirectoryPath(workingDir);
                string opFull = FullDirectoryPath(operationDir);
                string anchor = RelativeAnchorPath(rootFull, opFull);
                if (anchor == null)
                    return; // operation dir outside WorkingDir: do not persist

                SvnWcInfo rootInfo = await TryReadWcInfoAsync(rootFull, token).ConfigureAwait(false);
                SvnWcInfo opInfo = await TryReadWcInfoAsync(opFull, token).ConfigureAwait(false);

                if (!IsUsableOperationRoot(opInfo, rootInfo))
                    return;

                bool changed = !string.Equals(WcAnchorLocalPath ?? string.Empty, anchor, StringComparison.Ordinal);

                WcAnchorLocalPath = anchor;
                TrySaveForIfCurrent(workingDir);

                if (changed)
                {
                    SVNLogBridge.LogLine("<color=" + SVNColors.Success + ">[Paths]</color> WC anchor auto-set: '" +
                        anchor + "' (" + opFull.Replace('\\', '/') + ")");
                }
            }
            finally
            {
                AutoAnchorGate.Release();
            }
        }

        /// <summary>
        /// Project-change / warm-up entry point: load settings for the project,
        /// auto-resolve and save the anchor, return the operation directory.
        /// </summary>
        public static async Task<string> EnsureAnchorAsync(string workingDir, CancellationToken token = default)
        {
            SvnPathSettings settings = LoadFor(workingDir);
            return await settings.ResolveOperationDirAsync(workingDir, token).ConfigureAwait(false);
        }

        public static async Task RememberAnchorForAsync(string workingDir, string operationDir,
            CancellationToken token = default)
        {
            SvnPathSettings settings = LoadFor(workingDir);
            await settings.RememberAnchorAsync(workingDir, operationDir, token).ConfigureAwait(false);
        }

        // Called by LoadForAsync on first use, when both repo root and anchor
        // are empty. This only seeds settings; ResolveOperationDirAsync then
        // validates/repairs the anchor against the real working copy.
        private static async Task<bool> AutoDetectSettingsAsync(SvnPathSettings settings, string workingDir,
            CancellationToken token = default)
        {
            if (settings == null || string.IsNullOrWhiteSpace(workingDir))
                return false;

            try
            {
                token.ThrowIfCancellationRequested();

                SvnWcInfo info = await SvnWcInfo.ReadAsync(workingDir, token).ConfigureAwait(false);

                if (info == null)
                    return false;

                if (settings.AutoDetectRepoRoot && !string.IsNullOrWhiteSpace(info.RepoRoot))
                {
                    settings.RepoRootUrl = TrimUrl(info.RepoRoot);
                }

                if (info.RepoPath.Length > 0)
                {
                    // WorkingDir itself is below repo root. Anchor may still
                    // be repaired by ResolveOperationDirAsync if this is a
                    // container such as ^/branches.
                    settings.WcAnchorLocalPath = string.Empty;
                }
                else
                {
                    // Container checkout ^/. Seed the usual local trunk
                    // folder only when it exists. ResolveOperationDirAsync
                    // validates it with svn info before anything is saved.
                    bool hasTrunk = Directory.Exists(Path.Combine(workingDir, "trunk"));
                    bool hasMain = Directory.Exists(Path.Combine(workingDir, "main"));

                    if (hasMain && !hasTrunk)
                    {
                        settings.TrunkPath = "main";
                        settings.WcAnchorLocalPath = "main";
                    }
                    else if (hasTrunk)
                    {
                        settings.WcAnchorLocalPath = Def(settings.TrunkPath, "trunk");
                    }
                    else
                    {
                        settings.WcAnchorLocalPath = string.Empty;
                    }
                }

                SVNLogBridge.LogLine("<color=" + SVNColors.Success + ">[Paths]</color> Auto-detected: Repo root='" +
                    settings.RepoRootUrl + "', WC anchor='" + settings.WcAnchorLocalPath + "', Trunk='" +
                    settings.TrunkPath + "', Branches='" + settings.BranchesPath + "', Tags='" +
                    settings.TagsPath + "'");

                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogLine("<color=" + SVNColors.Warning + ">[Paths]</color> Auto-detect failed: " + ex.Message);
                return false;
            }
        }

        private async Task<string> ResolveOperationDirLockedAsync(string workingDir, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            string rootFull = FullDirectoryPath(workingDir);

            // Root info and saved-anchor info are independent reads.
            // Sequentially they cost two svn info calls (~104 ms);
            // in parallel the validation costs about one.
            Task<SvnWcInfo> rootInfoTask = TryReadWcInfoAsync(rootFull, token);

            string saved = NormalizeSavedAnchor(rootFull, WcAnchorLocalPath);
            string savedDir = null;
            Task<SvnWcInfo> savedInfoTask = null;

            if (!string.IsNullOrEmpty(saved))
            {
                savedDir = CombineUnderWorkingDir(rootFull, saved);
                if (savedDir != null && Directory.Exists(savedDir))
                    savedInfoTask = TryReadWcInfoAsync(savedDir, token);
            }

            SvnWcInfo[] infos = await Task.WhenAll(
                    rootInfoTask,
                    savedInfoTask ?? Task.FromResult<SvnWcInfo>(null))
                .ConfigureAwait(false);

            SvnWcInfo rootInfo = infos[0];
            SvnWcInfo savedInfo = infos[1];

            bool changed = false;

            if (rootInfo != null)
                changed |= UpdateRepoRootFrom(rootInfo);

            // 1. Saved/manual anchor wins only when it is still usable.
            //    A local "trunk" folder switched to branches/Asuka is usable.
            //    This also works when WorkingDir itself is not a WC but
            //    contains a separate trunk/branch checkout.
            if (savedInfoTask != null)
            {
                if (IsUsableOperationRoot(savedInfo, rootInfo))
                {
                    changed |= UpdateRepoRootFrom(savedInfo);

                    if (!string.Equals(WcAnchorLocalPath, saved, StringComparison.Ordinal))
                    {
                        WcAnchorLocalPath = saved;
                        changed = true;
                    }

                    if (changed)
                        TrySaveForIfCurrent(workingDir);

                    return savedDir.Replace('\\', '/');
                }
                // Empty/stale/container anchor: fall through and auto-repair.
            }

            // 2. WorkingDir itself is the branch/trunk/tag root.
            if (rootInfo != null && IsUsableOperationRoot(rootInfo, rootInfo))
            {
                if (!string.IsNullOrEmpty(WcAnchorLocalPath))
                {
                    WcAnchorLocalPath = string.Empty;
                    changed = true;
                }

                if (changed)
                    TrySaveForIfCurrent(workingDir);

                return rootFull.Replace('\\', '/');
            }

            // 3. Container checkout (^/, ^/branches, layout root, ...),
            //    or a plain folder containing a separate checkout:
            //    detect the local operation folder and save it as anchor.
            List<AutoAnchorCandidate> candidates = await FindAutoAnchorCandidatesAsync(rootFull, rootInfo, token)
                    .ConfigureAwait(false);

            if (candidates.Count == 0)
            {
                if (rootInfo == null)
                {
                    throw new SvnPathException("WorkingDir is not an SVN working copy and contains " +
                        "no versioned local trunk/branch folder: " + workingDir);
                }

                throw new SvnPathException("Auto-anchor could not find a versioned local trunk/branch " +
                    "folder under '" + workingDir + "'. WorkingDir is a container " +
                    "checkout ('" + (rootInfo.RelativeUrl ?? "^/") + "'). " +
                    "Update/check out the trunk or branch folder, or set WC anchor " + "manually as an override.");
            }

            AutoAnchorCandidate chosen = null;
            if (candidates[0].Priority == 0)
            {
                // Local trunk folder is the operation folder in this workflow,
                // even when it is currently switched to a branch.
                chosen = candidates[0];
            }
            else if (candidates.Count == 1)
            {
                chosen = candidates[0];
            }
            else
            {
                string list = string.Join(", ", candidates.Select(c => "'" + c.Anchor + "'").ToArray());
                throw new SvnPathException("Auto-anchor is ambiguous under '" + workingDir + "': " +
                    "no local trunk folder, but multiple branch/tag folders " +
                    "exist (" + list + "). Switch once from the intended folder " +
                    "or set WC anchor manually as an override; after that it is " + "remembered automatically.");
            }

            changed |= UpdateRepoRootFrom(chosen.Info);

            bool anchorChanged = !string.Equals(WcAnchorLocalPath ?? string.Empty, chosen.Anchor,
                StringComparison.Ordinal);

            if (anchorChanged)
            {
                WcAnchorLocalPath = chosen.Anchor;
                changed = true;
            }

            if (changed && TrySaveForIfCurrent(workingDir) && anchorChanged)
            {
                SVNLogBridge.LogLine("<color=" + SVNColors.Success + ">[Paths]</color> WC anchor auto-set: '" +
                    chosen.Anchor + "' (" + chosen.Dir.Replace('\\', '/') + ")");
            }

            return chosen.Dir.Replace('\\', '/');
        }

        private bool UpdateRepoRootFrom(SvnWcInfo info)
        {
            if (!AutoDetectRepoRoot || info == null || string.IsNullOrWhiteSpace(info.RepoRoot))
            {
                return false;
            }

            string repoRoot = TrimUrl(info.RepoRoot);

            if (string.Equals(RepoRootUrl ?? string.Empty, repoRoot, StringComparison.Ordinal))
            {
                return false;
            }

            RepoRootUrl = repoRoot;
            return true;
        }

        private async Task<List<AutoAnchorCandidate>> FindAutoAnchorCandidatesAsync(string rootFull,
            SvnWcInfo rootInfo, CancellationToken token)
        {
            var result = new List<AutoAnchorCandidate>();
            var seen = new HashSet<string>(PathComparer);

            // Local trunk folder first. With a layout root, try both
            // "<layout>/<trunk>" and "<trunk>"; svn info decides.
            foreach (string anchor in LocalLayoutPaths(Def(TrunkPath, "trunk")))
            {
                await TryAddAutoAnchorCandidateAsync(result, seen, rootFull, anchor, 0, rootInfo, token)
                    .ConfigureAwait(false);
            }

            if (result.Count > 0)
                return result;

            // Branch roots from every configured pattern, not only
            // branches/<name>: branches/feature/<name>, hotfixes/<name>,
            // shelves/<team>/<name>, exact roots, ...
            await AddPatternCandidatesAsync(
                    result, seen, rootFull,
                    SvnLayoutResolver.GetEffectiveBranchPatterns(this),
                    1, rootInfo, token)
                .ConfigureAwait(false);

            if (result.Count > 0)
                return result;

            await AddPatternCandidatesAsync(
                    result, seen, rootFull,
                    SvnLayoutResolver.GetEffectiveTagPatterns(this),
                    2, rootInfo, token)
                .ConfigureAwait(false);

            return result;
        }

        private IEnumerable<string> LocalLayoutPaths(string leaf)
        {
            leaf = (leaf ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
            if (leaf.Length == 0)
                yield break;

            string layout = LayoutRootNorm;
            if (layout.Length > 0)
                yield return layout + "/" + leaf;

            yield return leaf;
        }

        private async Task AddPatternCandidatesAsync(
            List<AutoAnchorCandidate> result,
            HashSet<string> seen,
            string rootFull,
            List<string> repoPatterns,
            int priority,
            SvnWcInfo rootInfo,
            CancellationToken token)
        {
            foreach (string repoPattern in repoPatterns)
            {
                string relative = SvnLayoutResolver.GetLayoutRelativePath(repoPattern, this);

                // WorkingDir may be the repo root, the layout root, or a
                // plain folder containing the checkout: try the local
                // pattern with and without the layout prefix. svn info
                // in TryAddAutoAnchorCandidateAsync decides.
                foreach (string localPattern in LocalLayoutPaths(relative))
                {
                    await ExpandLocalPatternAsync(
                            result, seen, rootFull, localPattern,
                            priority, rootInfo, token)
                        .ConfigureAwait(false);
                }
            }
        }

        private async Task ExpandLocalPatternAsync(
            List<AutoAnchorCandidate> result,
            HashSet<string> seen,
            string rootFull,
            string localPattern,
            int priority,
            SvnWcInfo rootInfo,
            CancellationToken token)
        {
            var current = new List<string> { string.Empty };

            foreach (string segment in localPattern.Split('/'))
            {
                var next = new HashSet<string>(PathComparer);

                if (segment != "*")
                {
                    foreach (string prefix in current)
                    {
                        next.Add(prefix.Length == 0
                            ? segment
                            : prefix + "/" + segment);
                    }
                }
                else
                {
                    foreach (string prefix in current)
                    {
                        string parentDir = prefix.Length == 0
                            ? rootFull
                            : CombineUnderWorkingDir(rootFull, prefix);

                        if (parentDir == null || !Directory.Exists(parentDir))
                            continue;

                        string[] children;

                        try
                        {
                            children = Directory.GetDirectories(parentDir);
                        }
                        catch
                        {
                            continue;
                        }

                        Array.Sort(children, StringComparer.OrdinalIgnoreCase);

                        foreach (string child in children)
                        {
                            string name = Path.GetFileName(child.TrimEnd('\\', '/'));

                            if (string.IsNullOrWhiteSpace(name) ||
                                string.Equals(name, ".svn", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            next.Add(prefix.Length == 0
                                ? name
                                : prefix + "/" + name);
                        }
                    }
                }

                current = next.ToList();

                if (current.Count == 0 || current.Count > 512)
                    return;
            }

            foreach (string anchor in current)
            {
                token.ThrowIfCancellationRequested();

                await TryAddAutoAnchorCandidateAsync(
                        result, seen, rootFull, anchor,
                        priority, rootInfo, token)
                    .ConfigureAwait(false);
            }
        }

        private async Task TryAddAutoAnchorCandidateAsync(List<AutoAnchorCandidate> result, HashSet<string> seen,
            string rootFull, string anchor, int priority, SvnWcInfo rootInfo, CancellationToken token)
        {
            if (string.IsNullOrWhiteSpace(anchor) || !seen.Add(anchor))
                return;

            string dir = CombineUnderWorkingDir(rootFull, anchor);
            if (dir == null || !Directory.Exists(dir))
                return;

            SvnWcInfo info = await TryReadWcInfoAsync(dir, token).ConfigureAwait(false);

            if (!IsUsableOperationRoot(info, rootInfo))
                return;

            result.Add(new AutoAnchorCandidate
            {
                Anchor = anchor,
                Dir = dir,
                Priority = priority,
                Info = info
            });
        }

        private bool IsUsableOperationRoot(SvnWcInfo info, SvnWcInfo rootInfo)
        {
            if (info == null)
                return false;

            // Trunk itself, or a path matched exactly by a configured
            // branch/tag pattern. A subfolder of such a root and a
            // path outside the configured layout are never roots.
            if (!SvnLayoutResolver.IsOperationRoot(info.RepoPath, this))
                return false;

            if (rootInfo != null)
            {
                if (!string.IsNullOrWhiteSpace(rootInfo.RepoRoot) && !string.IsNullOrWhiteSpace(info.RepoRoot) &&
                    !UrlsEqual(rootInfo.RepoRoot, info.RepoRoot))
                {
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(rootInfo.Uuid) && !string.IsNullOrWhiteSpace(info.Uuid) &&
                    !string.Equals(rootInfo.Uuid, info.Uuid, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool UrlsEqual(string a, string b)
        {
            string left = TrimUrl(a);
            string right = TrimUrl(b);

            if (Uri.TryCreate(left, UriKind.Absolute, out Uri leftUri) &&
                Uri.TryCreate(right, UriKind.Absolute, out Uri rightUri))
            {
                return string.Equals(leftUri.Scheme, rightUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(leftUri.Host, rightUri.Host, StringComparison.OrdinalIgnoreCase) &&
                       leftUri.Port == rightUri.Port && string.Equals(leftUri.AbsolutePath.TrimEnd('/'),
                           rightUri.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
            }

            return string.Equals(left, right, StringComparison.Ordinal);
        }

        private static bool IsRepoPathAncestor(string ancestor, string path)
        {
            return !string.IsNullOrEmpty(ancestor) && !string.IsNullOrEmpty(path) &&
                   path.StartsWith(ancestor + "/", StringComparison.Ordinal);
        }

        private static async Task<SvnWcInfo> TryReadWcInfoAsync(string dir, CancellationToken token)
        {
            try
            {
                return await SvnWcInfo.ReadAsync(dir, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeSavedAnchor(string rootFull, string raw)
        {
            string anchor = NormalizeAnchorValue(raw);

            if (anchor.Length == 0 || anchor == ".")
                return string.Empty;

            // Tolerate an absolute path saved by older UI versions.
            if (Path.IsPathRooted(anchor))
            {
                return RelativeAnchorPath(rootFull, FullDirectoryPath(anchor));
            }

            if (anchor.Split('/').Any(s => s == ".." || s == "."))
                return null;

            return anchor;
        }

        private static string CombineUnderWorkingDir(string rootFull, string anchor)
        {
            if (string.IsNullOrWhiteSpace(anchor))
                return rootFull;

            if (Path.IsPathRooted(anchor) || anchor.Split('/').Any(s => s == ".." || s == "."))
            {
                return null;
            }

            char sep = Path.DirectorySeparatorChar;
            string full = FullDirectoryPath(Path.Combine(rootFull, anchor.Replace('/', sep)));

            return RelativeAnchorPath(rootFull, full) == null ? null : full;
        }

        private static string RelativeAnchorPath(string rootFull, string opFull)
        {
            string root = FullDirectoryPath(rootFull);
            string op = FullDirectoryPath(opFull);

            if (root.Length == 0 || op.Length == 0)
                return null;

            if (string.Equals(root, op, PathComparison))
                return string.Empty;

            string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root
                : root + Path.DirectorySeparatorChar;

            if (!op.StartsWith(prefix, PathComparison))
                return null;

            return op.Substring(prefix.Length).Replace('\\', '/');
        }

        private static string FullDirectoryPath(string path)
        {
            string trimmed = (path ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return string.Empty;

            string full = Path.GetFullPath(trimmed);
            string root = Path.GetPathRoot(full) ?? string.Empty;

            if (full.Length > root.Length)
                full = full.TrimEnd('\\', '/');

            return full;
        }

        private static string Norm(string path)
        {
            string trimmed = (path ?? string.Empty).Trim();
            if (trimmed.Length == 0)
                return string.Empty;

            try
            {
                if (Path.IsPathRooted(trimmed))
                {
                    string rooted = FullDirectoryPath(trimmed).Replace('\\', '/');

                    return rooted.Length > 1 && !rooted.EndsWith(":/", StringComparison.Ordinal)
                        ? rooted.TrimEnd('/')
                        : rooted;
                }
            }
            catch
            {
                // Fall through to lexical normalization.
            }

            string normalized = trimmed.Replace('\\', '/');

            while (normalized.Contains("//"))
                normalized = normalized.Replace("//", "/");

            return normalized.TrimEnd('/');
        }

        private static string NormalizeLayoutPath(string value, string fallback)
        {
            string raw = (value ?? string.Empty).Trim().Replace('\\', '/');

            if (raw.Length == 0)
                return fallback;

            if (raw.Any(c => c == '"' || c == '\'' || c == '@' || c == ':' || char.IsControl(c)))
            {
                return fallback;
            }

            string[] segments = raw.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0 || segments.Any(s => s == "." || s == ".." || s != s.Trim()))
            {
                return fallback;
            }

            return string.Join("/", segments);
        }

        private static string Def(string value, string fallback)
        {
            return NormalizeLayoutPath(value, fallback);
        }

        private static string Join(string a, string b)
        {
            if (string.IsNullOrEmpty(a))
                return b ?? string.Empty;

            if (string.IsNullOrEmpty(b))
                return a;

            return $"{a}/{b}";
        }
    }
}
