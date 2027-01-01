using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNStatus : SVNBase, IDisposable
    {
        public event Action OnSelectionChanged;

        private List<SvnTreeElement> _flatTreeData = new List<SvnTreeElement>();
        private List<SvnTreeElement> _commitTreeData;
        private bool _isCurrentViewIgnored = false;
        private long totalCommitBytes = 0;
        private CancellationTokenSource _cts;
        private int _activeRefreshId = 0;
        private const bool ENABLE_FILE_SIZES = true;
        private CancellationTokenSource _projectSwitchDebounceCts;

        private string _lastFlatTreeFingerprint;
        private bool _viewWasCleared;
        private int _pendingSelectionRefresh;
        private volatile bool _disposed;

        private const int VisibleWarningThreshold = 5000;

        private static readonly Dictionary<string, (DateTime time, HashSet<string> data)> _protectionCacheMap
            = new Dictionary<string, (DateTime, HashSet<string>)>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan ProtectionCacheDuration = TimeSpan.FromMinutes(2);
        private static readonly object _protectionCacheLock = new object();
        private static long _lastProtectionPruneTick;
        private static int _protectionCacheGeneration;

        private static readonly Dictionary<string, (DateTime time, Dictionary<string, SVNLockDetails> data)> _lockCacheMap
            = new Dictionary<string, (DateTime, Dictionary<string, SVNLockDetails>)>(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan LockCacheDuration = TimeSpan.FromMinutes(2);
        private static readonly object _cacheLock = new object();
        private static long _lastLockPruneTick;
        private static int _lockCacheGeneration;

        public bool ShowUnversionedFiles { get; set; } = true;
        public static SVNStatus Current { get; private set; }

        public SVNStatus(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            Current = this;
            UnityMainThreadDispatcher.EnsureExists();
            if (manager != null) manager.OnProjectChanged += HandleProjectChanged;
        }

#if UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Interlocked.Increment(ref _lockCacheGeneration);
            Interlocked.Increment(ref _protectionCacheGeneration);
            Interlocked.Exchange(ref _lastLockPruneTick, 0);
            Interlocked.Exchange(ref _lastProtectionPruneTick, 0);
            lock (_cacheLock) _lockCacheMap.Clear();
            lock (_protectionCacheLock) _protectionCacheMap.Clear();
            Current = null;
        }
#endif

        private static bool IsTransientStatus(string text) =>
            text != null && (text.Contains("Scanning") || text.Contains("Refreshing") || text.Contains("Loading"));

        private void ClearTransientTreeStatusTexts()
        {
            if (svnUI == null) return;
            if (svnUI.TreeDisplay != null && IsTransientStatus(svnUI.TreeDisplay.text)) svnUI.TreeDisplay.text = "";
            if (svnUI.CommitTreeDisplay != null && IsTransientStatus(svnUI.CommitTreeDisplay.text)) svnUI.CommitTreeDisplay.text = "";
        }

        private void HealTreeStatusTextsOnRender()
        {
            if (_flatTreeData == null || _flatTreeData.Count == 0) return;
            ClearTransientTreeStatusTexts();
        }

        public void ClearStaleTreeStatusTexts()
        {
            if (IsProcessing) return;
            RunOnMainThread(() =>
            {
                if (IsProcessing) return;
                ClearTransientTreeStatusTexts();
            });
        }

        private void WriteTreeStatus(int refreshId, string treeText, string commitText, bool clearTreeViews = false)
        {
            RunOnMainThread(() =>
            {
                if (_disposed || Volatile.Read(ref _activeRefreshId) != refreshId) return;
                if (svnUI == null) return;

                if (svnUI.TreeDisplay != null && treeText != null) svnUI.TreeDisplay.text = treeText;
                if (svnUI.CommitTreeDisplay != null && commitText != null) svnUI.CommitTreeDisplay.text = commitText;

                if (clearTreeViews)
                {
                    svnUI.SvnTreeView?.ClearView();
                    svnUI.SVNCommitTreeDisplay?.ClearView();
                    _lastFlatTreeFingerprint = null;
                }
            });
        }

        // POPRAWKA: wczesniej fingerprint budowal ogromny string StringBuilderem, Count * 40 znakow,
        // przy 20k plikow to ponad 1 MB alokacji na kazdy refresh. Teraz liczymy tylko hash FNV-1a,
        // bez budowania stringa. Porownanie w ExecuteRefresh dziala tak samo, bo zwracamy string z hasha.
        private static string BuildFlatTreeFingerprint(List<SvnTreeElement> elements)
        {
            if (elements == null) return "null";
            if (elements.Count == 0) return "empty";

            unchecked
            {
                ulong hash = 1469598103934665603UL;
                hash ^= (ulong)elements.Count;
                hash *= 1099511628211UL;

                foreach (var e in elements)
                {
                    hash = MixHash(hash, e.FullPath);
                    hash = MixHash(hash, e.Status);
                    hash = MixHash(hash, e.Size);
                    hash = MixHash(hash, (ulong)e.Bytes);
                    hash = MixHash(hash, e.IsFolder ? 1UL : 0UL);
                    hash = MixHash(hash, e.LockedByMe ? 1UL : 0UL);
                    hash = MixHash(hash, e.LockedByOther ? 1UL : 0UL);
                    hash = MixHash(hash, e.IsProtected ? 1UL : 0UL);
                    // FIX: zaznaczenie i rozwiniecie tez sa czescia widoku.
                    hash = MixHash(hash, e.IsChecked ? 1UL : 0UL);
                    hash = MixHash(hash, e.IsExpanded ? 1UL : 0UL);
                    hash = MixHash(hash, e.IsVisible ? 1UL : 0UL);
                }

                return hash.ToString("X16") + ":" + elements.Count;
            }
        }

        private static ulong MixHash(ulong hash, string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                hash ^= 0x9E3779B97F4A7C15UL;
                hash *= 1099511628211UL;
                return hash;
            }
            foreach (char c in s)
            {
                hash ^= (ulong)c;
                hash *= 1099511628211UL;
            }
            hash ^= 0xFFUL;
            hash *= 1099511628211UL;
            return hash;
        }

        private static ulong MixHash(ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
            return hash;
        }

        private static bool IsInsideSvnAdminDirFast(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            if (fullPath.IndexOf(".svn", StringComparison.OrdinalIgnoreCase) < 0) return false;
            return SvnPathUtils.IsInsideSvnAdminDir(fullPath);
        }

        public void UpdateAllStatisticsUI(SvnStats stats, bool isIgnoredView)
        {
            if (svnUI == null) return;

            if (svnUI.StatsText != null)
            {
                string obstructedPart = stats.ObstructedCount > 0
                    ? $" | <color={SVNColors.StatusObstructed}>Obs (~): {stats.ObstructedCount}</color>" : "";

                string statsContent = isIgnoredView
                    ? $"<color=#444444><b>VIEW: IGNORED</b></color> | " +
                      $"<color={SVNColors.DirHex}>Folders: {stats.IgnoredFolderCount}</color> | " +
                      $"<color={SVNColors.FileHex}>Files: {stats.IgnoredFileCount}</color> | " +
                      $"Total Ignored: <color={SVNColors.StatusDefault}>{stats.IgnoredCount}</color>"
                    : $"<color={SVNColors.DirHex}>Folders: {stats.FolderCount}</color> | " +
                      $"<color={SVNColors.FileHex}>Files: {stats.FileCount}</color> | " +
                      $"<color={SVNColors.StatusModified}>Mod (M): {stats.ModifiedCount}</color> | " +
                      $"<color={SVNColors.StatusAdded}>Add (A): {stats.AddedCount}</color> | " +
                      $"<color={SVNColors.StatusUnversioned}>New (?): {stats.NewFilesCount}</color> | " +
                      $"<color={SVNColors.StatusDeleted}>Del (D/!): {stats.DeletedCount}</color> | " +
                      $"<color={SVNColors.StatusReplaced}>Rep (R): {stats.ReplacedCount}</color> | " +
                      $"<color={SVNColors.StatusConflict}>Conf (C): {stats.ConflictsCount}</color>{obstructedPart}";

                SVNLogBridge.UpdateUIField(svnUI.StatsText, statsContent, "STATS", append: false);
            }

            if (svnUI.CommitStatsText != null)
            {
                if (isIgnoredView)
                {
                    SVNLogBridge.UpdateUIField(svnUI.CommitStatsText,
                        $"<color={SVNColors.Warning}>Switch to 'Modified' view to see commit details.</color>",
                        "STATS", append: false);
                }
                else
                {
                    int totalToCommit = stats.ModifiedCount + stats.AddedCount + stats.NewFilesCount + stats.DeletedCount + stats.ReplacedCount;
                    string conflictPart = stats.ConflictsCount > 0 ? $" | <color={SVNColors.Error}><b> CONFLICTS (C): {stats.ConflictsCount}</b></color>" : "";
                    string obstructedPart = stats.ObstructedCount > 0 ? $" | <color={SVNColors.StatusObstructed}><b> OBSTRUCTED (~): {stats.ObstructedCount}</b></color>" : "";

                    string commitStats =
                        $"<b>Pending Changes:</b> " +
                        $"<color={SVNColors.StatusModified}>M: {stats.ModifiedCount}</color> | " +
                        $"<color={SVNColors.StatusAdded}>A: {stats.AddedCount}</color> | " +
                        $"<color={SVNColors.StatusUnversioned}>?: {stats.NewFilesCount}</color> | " +
                        $"<color={SVNColors.StatusDeleted}>D/!: {stats.DeletedCount}</color> | " +
                        $"<color={SVNColors.StatusReplaced}>R: {stats.ReplacedCount}</color> | " +
                        $"<color={SVNColors.StatusDefault}><b>Total: {totalToCommit}</b></color>{conflictPart}{obstructedPart}";

                    SVNLogBridge.UpdateUIField(svnUI.CommitStatsText, commitStats, "STATS", append: false);
                }
            }
        }

        public static async Task<Dictionary<string, SvnChangeInfo>> GetChangesDictionaryAsync(
    string workingDir, bool expandUnversioned = true, CancellationToken cancellationToken = default)
        {
            const int svnStatusPrefixLength = 8;
            const string allowedSvnStatuses = "MA?!DC~R";
            const string directoryLabel = "DIR";
            const string fileLabel = "FILE";

            if (string.IsNullOrWhiteSpace(workingDir))
                return new Dictionary<string, SvnChangeInfo>(StringComparer.OrdinalIgnoreCase);

            workingDir = workingDir.Replace("\\", "/").TrimEnd('/');

            string output = await SvnRunner.RunAsync("status --ignore-externals", workingDir, token: cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
                return new Dictionary<string, SvnChangeInfo>(2048, StringComparer.OrdinalIgnoreCase);

            var statusDict = await Task.Run(() =>
            {
                var dict = new Dictionary<string, SvnChangeInfo>(2048, StringComparer.OrdinalIgnoreCase);
                using var lineReader = new StringReader(output);

                string line;
                while ((line = lineReader.ReadLine()) != null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (line.Length < svnStatusPrefixLength) continue;

                    char itemStatus = line[0];
                    char propStatus = line[1];
                    char treeConflictStatus = line.Length > 6 ? line[6] : ' ';

                    if (treeConflictStatus == 'C' || propStatus == 'C') { itemStatus = 'C'; propStatus = ' '; }

                    char activeChar = itemStatus != ' ' ? char.ToUpperInvariant(itemStatus) : char.ToUpperInvariant(propStatus);
                    if (allowedSvnStatuses.IndexOf(activeChar) < 0) continue;

                    string stat = activeChar.ToString();
                    string rawPath = line.Substring(svnStatusPrefixLength).TrimStart();
                    string cleanPath = SvnRunner.SanitizeSvnPath(rawPath);

                    if (!string.IsNullOrEmpty(cleanPath))
                        cleanPath = cleanPath.Replace('\\', '/').Trim().Trim('/');

                    if (string.IsNullOrEmpty(cleanPath) || cleanPath == ".")
                    {
                        if (cleanPath == ".")
                            dict["."] = new SvnChangeInfo { Status = stat, Size = directoryLabel, Bytes = 0, Exists = true };
                        continue;
                    }

                    string fullPathNative = (workingDir + "/" + cleanPath).Replace('/', Path.DirectorySeparatorChar);
                    bool existsOnDisk = false;
                    bool isDeletedOrMissing = (activeChar == 'D' || activeChar == '!');
                    string sizeLabel = fileLabel;
                    long bytes = 0;

                    if (!isDeletedOrMissing)
                    {
                        if (Directory.Exists(fullPathNative)) { existsOnDisk = true; sizeLabel = directoryLabel; }
                        else if (File.Exists(fullPathNative))
                        {
                            existsOnDisk = true;
                            try { bytes = new FileInfo(fullPathNative).Length; } catch { bytes = 0; }
                        }
                    }
                    else
                    {
                        // FIX: scheduled delete czesto nadal istnieje na dysku, typ bierzemy z dysku,
                        // a nie z heurystyki rozszerzenia (folder z kropka, plik bez rozszerzenia).
                        if (Directory.Exists(fullPathNative)) { existsOnDisk = true; sizeLabel = directoryLabel; }
                        else if (File.Exists(fullPathNative)) { existsOnDisk = true; sizeLabel = fileLabel; }
                        else
                        {
                            string nameOnly = cleanPath.Contains('/') ? cleanPath.Substring(cleanPath.LastIndexOf('/') + 1) : cleanPath;
                            bool hasExtension = nameOnly.LastIndexOf('.') > 0;
                            sizeLabel = hasExtension ? fileLabel : directoryLabel;
                        }
                    }

                    dict[cleanPath] = new SvnChangeInfo { Status = stat, Size = sizeLabel, Bytes = bytes, Exists = existsOnDisk };
                }

                // FIX: usuniety/brakujacy wpis majacy dzieci w statusie jest folderem,
                // nawet gdy nazwa ma kropke i nie ma go juz na dysku.
                var parentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var key in dict.Keys)
                {
                    string parent = key;
                    int slash;
                    while ((slash = parent.LastIndexOf('/')) > 0)
                    {
                        parent = parent.Substring(0, slash);
                        if (!parentPaths.Add(parent)) break;
                    }
                }
                foreach (var key in new List<string>(dict.Keys))
                {
                    var info = dict[key];
                    if ((info.Status == "D" || info.Status == "!") &&
                        parentPaths.Contains(key) && info.Size != directoryLabel)
                    {
                        info.Size = directoryLabel;
                        dict[key] = info;
                    }
                }

                if (expandUnversioned)
                {
                    var dirsToExpand = new List<string>();
                    foreach (var kvp in dict)
                    {
                        if (kvp.Value.Status == "?" && kvp.Value.Size == directoryLabel)
                            dirsToExpand.Add(kvp.Key);
                    }

                    string workingPrefix = workingDir + "/";

                    // FIX: zagniezdzony root ? nie moze byc skanowany drugi raz,
                    // a root bedacy junctionem/symlinkiem nie moze wyprowadzic skanu poza WC.
                    dirsToExpand.Sort((a, b) => a.Length.CompareTo(b.Length));
                    var expandedRoots = new List<string>();
                    int skippedDirs = 0;

                    foreach (var dirRelPath in dirsToExpand)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        bool alreadyCovered = false;
                        foreach (var expandedRoot in expandedRoots)
                        {
                            if (dirRelPath.StartsWith(expandedRoot + "/", StringComparison.OrdinalIgnoreCase))
                            {
                                alreadyCovered = true;
                                break;
                            }
                        }
                        if (alreadyCovered) continue;

                        string fullDirPathNative = (workingDir + "/" + dirRelPath).Replace('/', Path.DirectorySeparatorChar);
                        if (!Directory.Exists(fullDirPathNative)) continue;

                        try
                        {
                            if ((new DirectoryInfo(fullDirPathNative).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        }
                        catch { continue; }

                        expandedRoots.Add(dirRelPath);

                        var dirQueue = new Queue<string>();
                        dirQueue.Enqueue(fullDirPathNative);

                        while (dirQueue.Count > 0)
                        {
                            string currentDir = dirQueue.Dequeue();
                            var pendingDirs = new List<DirectoryInfo>();

                            try
                            {
                                var dirInfo = new DirectoryInfo(currentDir);
                                foreach (var fsi in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();

                                    // FIX: junction/symlink nie moze wyprowadzic skanu poza WC
                                    // ani zapetlic ekspansji unversioned.
                                    if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                                    if (fsi is DirectoryInfo subDir)
                                    {
                                        pendingDirs.Add(subDir);
                                        continue;
                                    }

                                    if (!(fsi is FileInfo fileInfo)) continue;

                                    if (IsInsideSvnAdminDirFast(fsi.FullName)) continue;

                                    string normalizedFullPath = fsi.FullName.IndexOf('\\') >= 0 ? fsi.FullName.Replace('\\', '/') : fsi.FullName;
                                    if (!normalizedFullPath.StartsWith(workingPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                                    string fileRelPath = normalizedFullPath.Substring(workingDir.Length + 1).Trim('/');
                                    if (string.IsNullOrWhiteSpace(fileRelPath) || dict.ContainsKey(fileRelPath)) continue;

                                    long fileBytes = 0;
                                    try { fileBytes = fileInfo.Length; } catch { }
                                    dict[fileRelPath] = new SvnChangeInfo { Status = "?", Size = fileLabel, Bytes = fileBytes, Exists = true };
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { skippedDirs++; }

                            try
                            {
                                for (int i = 0; i < pendingDirs.Count; i++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var dirFsi = pendingDirs[i];
                                    if (IsInsideSvnAdminDirFast(dirFsi.FullName)) continue;

                                    string normalizedDirPath = dirFsi.FullName.IndexOf('\\') >= 0 ? dirFsi.FullName.Replace('\\', '/') : dirFsi.FullName;
                                    if (!normalizedDirPath.StartsWith(workingPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                                    string dirRel = normalizedDirPath.Substring(workingDir.Length + 1).Trim('/');
                                    if (string.IsNullOrWhiteSpace(dirRel) || dict.ContainsKey(dirRel)) continue;

                                    dict[dirRel] = new SvnChangeInfo { Status = "?", Size = directoryLabel, Bytes = 0, Exists = true };
                                    dirQueue.Enqueue(dirFsi.FullName);
                                }
                            }
                            catch (OperationCanceledException) { throw; }
                            catch { }
                        }
                    }

                    if (skippedDirs > 0)
                        SVNLogBridge.LogWarning($"[SVNStatus] Unversioned expansion skipped {skippedDirs} inaccessible folder(s).");
                }
                else
                {
                    var toRemove = new List<string>();
                    foreach (var kvp in dict)
                    {
                        if (kvp.Value.Status != "?") continue;
                        if (kvp.Value.Size != directoryLabel)
                        {
                            toRemove.Add(kvp.Key);
                            continue;
                        }
                        if (kvp.Key.IndexOf('/') < 0) continue;
                        string native = (workingDir + "/" + kvp.Key).Replace('/', Path.DirectorySeparatorChar);
                        if (Directory.Exists(native)) continue;
                        toRemove.Add(kvp.Key);
                    }
                    for (int i = 0; i < toRemove.Count; i++)
                        dict.Remove(toRemove[i]);
                }

                return dict;
            }, cancellationToken).ConfigureAwait(false);

            return statusDict;
        }

        public class SvnChangeInfo
        {
            public string Status;
            public string Size;
            public long Bytes;
            public bool Exists;
        }

        private static async Task<HashSet<string>> SafeGetProtectedPathsAsync(string root, CancellationToken token)
        {
            if (string.IsNullOrEmpty(root)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string cacheKey = root.Replace((char)92, (char)47).TrimEnd((char)47);
            if (string.IsNullOrEmpty(cacheKey)) cacheKey = root;
            int generationAtStart = Volatile.Read(ref _protectionCacheGeneration);

            lock (_protectionCacheLock)
            {
                if (Volatile.Read(ref _protectionCacheGeneration) == generationAtStart &&
                    _protectionCacheMap.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.time) < ProtectionCacheDuration)
                    return new HashSet<string>(cached.data, StringComparer.OrdinalIgnoreCase);
                generationAtStart = Volatile.Read(ref _protectionCacheGeneration);
            }

            try
            {
                var result = await SvnRunner.GetProtectedPathsAsync(root, token).ConfigureAwait(false);
                result ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                lock (_protectionCacheLock)
                {
                    long nowTick = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                    if (nowTick - Interlocked.Read(ref _lastProtectionPruneTick) > 120000)
                    {
                        Interlocked.Exchange(ref _lastProtectionPruneTick, nowTick);
                        var now = DateTime.UtcNow;
                        var keysToRemove = new List<string>();

                        foreach (var kvp in _protectionCacheMap)
                        {
                            if ((now - kvp.Value.time) > ProtectionCacheDuration)
                                keysToRemove.Add(kvp.Key);
                        }

                        foreach (var key in keysToRemove)
                            _protectionCacheMap.Remove(key);
                    }

                    // FIX: fetch sprzed ClearLockCache nie zapisuje starego wyniku do cache.
                    if (Volatile.Read(ref _protectionCacheGeneration) == generationAtStart)
                        _protectionCacheMap[cacheKey] = (DateTime.UtcNow, result);
                }
                return new HashSet<string>(result, StringComparer.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // FIX: blad pobrania ochrony to nie jest "brak chronionych plikow".
                // Jesli mamy chocby przeterminowany cache, uzywamy go, inaczej refresh
                // ma sie wywalic zamiast po cichu odblokowac chronione pliki w UI.
                lock (_protectionCacheLock)
                {
                    if (_protectionCacheMap.TryGetValue(cacheKey, out var stale))
                    {
                        SVNLogBridge.LogError($"[SVNStatus] Protected fetch failed, using stale cache: {ex.Message}");
                        return new HashSet<string>(stale.data, StringComparer.OrdinalIgnoreCase);
                    }
                }
                SVNLogBridge.LogError($"[SVNStatus] Protected fetch failed: {ex.Message}");
                throw;
            }
        }

        public void ApplyProtectionFlags(List<SvnTreeElement> elements, HashSet<string> protectedPaths)
        {
            if (elements == null || protectedPaths == null) return;
            string root = svnManager?.WorkingDir?.Replace("\\", "/").TrimEnd('/');
            bool hasRoot = !string.IsNullOrEmpty(root);

            foreach (var e in elements)
            {
                if (e == null || e.IsFolder || string.IsNullOrEmpty(e.FullPath)) continue;
                string p = e.FullPath.Replace('\\', '/').Trim().TrimStart('/');
                if (p.StartsWith("./")) p = p.Substring(2);
                if (hasRoot && p.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) p = p.Substring(root.Length + 1);
                e.IsProtected = protectedPaths.Contains(p);
            }
        }

        public void ToggleChildrenSelection(SvnTreeElement parentFolder, bool isChecked)
        {
            if (parentFolder == null || string.IsNullOrEmpty(parentFolder.FullPath)) return;
            UpdateListSelection(_flatTreeData, parentFolder.FullPath, isChecked);
            if (_commitTreeData != null) UpdateListSelection(_commitTreeData, parentFolder.FullPath, isChecked);
            // FIX: przodkowie musza sie przeliczyc tez przy zaznaczaniu, nie tylko odznaczaniu.
            UpdateParentSelection(_flatTreeData, parentFolder.FullPath);
            UpdateParentSelection(_commitTreeData, parentFolder.FullPath);
            NotifySelectionChanged();
        }

        public void UpdateParentSelection(string path)
        {
            UpdateParentSelection(_flatTreeData, path);
            UpdateParentSelection(_commitTreeData, path);
        }

        private void UpdateParentSelection(List<SvnTreeElement> list, string path)
        {
            if (list == null || list.Count == 0 || string.IsNullOrEmpty(path)) return;

            // POPRAWKA: wczesniej kazdy rodzic byl szukany linearnym foreach po calej liscie,
            // czyli O(glebokosc * N). Teraz slownik budowany raz na cale wywolanie.
            var byPath = new Dictionary<string, SvnTreeElement>(list.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var e in list)
            {
                if (e != null && !string.IsNullOrEmpty(e.FullPath) && !byPath.ContainsKey(e.FullPath))
                    byPath[e.FullPath] = e;
            }

            string currentPath = path;
            int lastSlash;

            while ((lastSlash = currentPath.LastIndexOf('/')) > 0)
            {
                string parentPath = currentPath.Substring(0, lastSlash);

                if (!byPath.TryGetValue(parentPath, out var parent) || !parent.IsFolder) break;

                bool hasOwnChange = parent.Status == "M" || parent.Status == "A" || parent.Status == "?" || parent.Status == "D" || parent.Status == "R" || parent.Status == "!";
                if (hasOwnChange)
                {
                    parent.IsChecked = true;
                }
                else
                {
                    string prefix = parentPath + "/";
                    int checkedCount = 0;
                    int totalCheckableDescendants = 0;

                    foreach (var e in list)
                    {
                        if (e != null && !string.IsNullOrEmpty(e.FullPath) &&
                            e.FullPath.Length > prefix.Length && e.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            bool countable = e.IsCheckable &&
                                (!e.IsFolder || e.Status == "M" || e.Status == "A" || e.Status == "?" ||
                                 e.Status == "D" || e.Status == "R" || e.Status == "!");
                            if (countable)
                            {
                                totalCheckableDescendants++;
                                if (e.IsChecked) checkedCount++;
                            }
                        }
                    }

                    parent.IsChecked = (totalCheckableDescendants > 0 && checkedCount == totalCheckableDescendants);
                }

                currentPath = parentPath;
            }
        }

        private void UpdateListSelection(List<SvnTreeElement> list, string path, bool isChecked)
        {
            if (list == null || list.Count == 0 || string.IsNullOrEmpty(path)) return;

            int startIndex = -1;
            for (int i = 0; i < list.Count; i++)
            {
                var el = list[i];
                if (el != null && string.Equals(el.FullPath, path, StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = i;
                    break;
                }
            }
            if (startIndex == -1) return;

            // FIX: zaznaczanie folderu nie moze zaznaczyc konfliktow i plikow lockowanych przez innych.
            list[startIndex].IsChecked = isChecked && list[startIndex].IsCheckable;
            string prefix = path.TrimEnd('/') + "/";

            for (int i = startIndex + 1; i < list.Count; i++)
            {
                var el = list[i];
                if (el != null && !string.IsNullOrEmpty(el.FullPath) &&
                    el.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    el.IsChecked = isChecked && el.IsCheckable;
                }
            }
        }

        public List<SvnTreeElement> GetCurrentData() => _flatTreeData;

        public int CountAllUnversionedInTree()
        {
            var snapshot = _flatTreeData;
            if (snapshot == null || snapshot.Count == 0) return 0;
            int n = 0;
            foreach (var e in snapshot) if (e != null && e.Status == "?") n++;
            return n;
        }

        public async Task<(bool ok, Dictionary<string, SVNLockDetails> locks, string error)>
    TryGetLocksAsync(string root, CancellationToken token = default, bool forceRefresh = false)
        {
            var empty = new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrEmpty(root))
                return (false, empty, "Brak katalogu roboczego (root).");

            if (SVNLogBridge.IsShuttingDown)
                return (false, empty, "Aplikacja jest zamykana.");

            var manager = svnManager ?? SVNManager.Instance;
            if (manager == null)
                return (false, empty, "Brak SVNManager.");

            string cacheKey = root.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(cacheKey)) cacheKey = root;

            int generationAtStart = Volatile.Read(ref _lockCacheGeneration);
            if (!forceRefresh)
            {
                lock (_cacheLock)
                {
                    if (Volatile.Read(ref _lockCacheGeneration) == generationAtStart &&
                        _lockCacheMap.TryGetValue(cacheKey, out var cached) &&
                        (DateTime.UtcNow - cached.time) < LockCacheDuration)
                        return (true, new Dictionary<string, SVNLockDetails>(cached.data, StringComparer.OrdinalIgnoreCase), null);
                    generationAtStart = Volatile.Read(ref _lockCacheGeneration);
                }
            }
            try
            {
                var lockModule = manager.GetModule<SVNLock>();
                if (lockModule == null)
                    return (false, empty, "Moduł SVNLock jest niedostępny.");

                var locks = await lockModule.GetDetailedLocks(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                if (locks == null)
                {
                    SVNLogBridge.LogToOutput("<color=yellow>[SVNStatus] Lock fetch unavailable - cache preserved.</color>");
                    return (false, empty, "Nie udało się pobrać locków z repozytorium.");
                }

                var result = new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < locks.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var l = locks[i];
                    if (l == null) continue;
                    // FIX: Path jest wzgledne wobec roota, FullPath moze byc absolutne
                    // i wtedy nie pasowaloby do FullPath elementow drzewa.
                    string lockPath = !string.IsNullOrWhiteSpace(l.Path) ? l.Path : l.FullPath;
                    if (string.IsNullOrWhiteSpace(lockPath)) continue;
                    string normalized = NormalizeLockPath(lockPath);
                    if (string.IsNullOrEmpty(normalized)) continue;
                    result[normalized] = l;
                }

                if (SVNLogBridge.IsShuttingDown)
                    return (false, empty, "Aplikacja jest zamykana.");

                lock (_cacheLock)
                {
                    PruneLockCache();
                    // FIX: fetch sprzed ClearLockCache nie zapisuje starych lockow do cache.
                    if (Volatile.Read(ref _lockCacheGeneration) == generationAtStart)
                        _lockCacheMap[cacheKey] = (DateTime.UtcNow, result);
                }

                return (true, new Dictionary<string, SVNLockDetails>(result, StringComparer.OrdinalIgnoreCase), null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (IsShutdownNoise(ex) &&
                (token.IsCancellationRequested || SVNLogBridge.IsShuttingDown || SVNStatus.Current == null))
            {
                SVNLogBridge.LogToOutput($"<color=yellow>[SVNStatus]</color> Lock fetch interrupted: {ex.Message}");
                return (false, empty, ex.Message);
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"Lock dictionary fetch failed: {ex.Message}");
                return (false, empty, ex.Message);
            }
        }

        public async Task<Dictionary<string, SVNLockDetails>> GetLocksDictionaryAsync(
            string root, CancellationToken token = default)
        {
            try
            {
                var (ok, locks, _) = await TryGetLocksAsync(root, token).ConfigureAwait(false);
                return ok
                    ? locks
                    : new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException)
            {
                return new Dictionary<string, SVNLockDetails>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static bool IsShutdownNoise(Exception ex)
        {
            if (ex == null) return false;
            if (ex is InvalidOperationException) return true;
            if (ex is System.ComponentModel.Win32Exception) return true;
            string msg = ex.Message ?? "";
            return msg.IndexOf("No process is associated", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("has exited", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("disposed", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("pipe has been ended", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("pipe is being closed", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void PruneLockCache()
        {
            // POPRAWKA: nie skanuj mapy przy kazdym pobraniu lockow, tylko raz na 2 min.
            long nowTick = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (nowTick - Interlocked.Read(ref _lastLockPruneTick) < 120000) return;
            Interlocked.Exchange(ref _lastLockPruneTick, nowTick);

            var now = DateTime.UtcNow;
            var keysToRemove = new List<string>();

            foreach (var kvp in _lockCacheMap)
            {
                if ((now - kvp.Value.time) > LockCacheDuration)
                {
                    keysToRemove.Add(kvp.Key);
                }
            }

            foreach (var key in keysToRemove)
            {
                _lockCacheMap.Remove(key);
            }
        }

        public static void ClearLockCache()
        {
            Interlocked.Increment(ref _lockCacheGeneration);
            Interlocked.Increment(ref _protectionCacheGeneration);
            lock (_cacheLock) _lockCacheMap.Clear();
            lock (_protectionCacheLock) _protectionCacheMap.Clear();
            SVNIgnore.InvalidateSvnRulesCache();
        }

        public void NotifySelectionChanged()
        {
            if (_disposed) return;
            if (Interlocked.Exchange(ref _pendingSelectionRefresh, 1) == 1)
            {
                InvokeSelectionChangedSafe();
                return;
            }
            RunOnMainThread(() =>
            {
                Interlocked.Exchange(ref _pendingSelectionRefresh, 0);
                RenderSelectionViews();
            });
            InvokeSelectionChangedSafe();
        }

        private void InvokeSelectionChangedSafe()
        {
            try { OnSelectionChanged?.Invoke(); }
            catch (Exception ex) { SVNLogBridge.LogError($"[SVNStatus] OnSelectionChanged handler: {ex.Message}"); }
        }

        private void RenderSelectionViews()
        {
            if (_disposed || svnUI == null) return;
            HealTreeStatusTextsOnRender();

            if (svnUI != null && svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
                RenderFlatTree(_flatTreeData);

            bool commitPanelVisible = svnUI.SVNCommitTreeDisplay != null && svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy;
            if (commitPanelVisible && _commitTreeData != null)
                RenderCommitTree(_commitTreeData);

            UpdateSelectedSizeDisplay();
        }

        // FIX: flat i commit dziela te same obiekty elementow, wiec IsCommitDelegate
        // trzeba ustawic tuz przed renderem kazdego widoku, inaczej rozmiar znika
        // z glownego drzewa po renderze panelu commita.
        private void RenderFlatTree(List<SvnTreeElement> data)
        {
            if (svnUI?.SvnTreeView == null) return;
            if (data != null)
                foreach (var e in data) if (e != null) e.IsCommitDelegate = false;
            svnUI.SvnTreeView.RefreshUI(data, this);
        }

        private void RenderCommitTree(List<SvnTreeElement> data)
        {
            if (svnUI?.SVNCommitTreeDisplay == null) return;
            if (data != null)
                foreach (var e in data) if (e != null) e.IsCommitDelegate = true;
            svnUI.SVNCommitTreeDisplay.RefreshUI(data, this);
        }

        public void ApplyLockColors(List<SvnTreeElement> elements, Dictionary<string, SVNLockDetails> lockDict)
        {
            if (elements == null || lockDict == null) return;
            string currentUser = svnManager?.CurrentUserName?.Trim();

            for (int i = 0; i < elements.Count; i++)
            {
                var e = elements[i];
                if (e == null) continue;

                e.LockedByMe = false;
                e.LockedByOther = false;
                e.IsCheckable = e.Status != "C" && e.Status != "~";

                if (string.IsNullOrEmpty(e.FullPath)) continue;

                string normalized = NormalizeLockPath(e.FullPath);
                if (lockDict.TryGetValue(normalized, out var lockInfo))
                {
                    string owner = lockInfo.Owner?.Trim();
                    bool isMine = !string.IsNullOrEmpty(owner) &&
                                  !string.IsNullOrEmpty(currentUser) &&
                                  string.Equals(owner, currentUser, StringComparison.OrdinalIgnoreCase);

                    e.LockedByMe = isMine;
                    e.LockedByOther = !isMine;
                    if (e.LockedByOther)
                    {
                        e.IsCheckable = false;
                        e.IsChecked = false;
                    }
                }
            }

            // FIX: folder zaznaczony tylko przez dziecko, ktore wlasnie odznaczylismy
            // jako lockowane przez innego, nie moze zostac sam zaznaczony. Inaczej
            // commit selected potraktuje go jak caly folder.
            var ancestorsWithCheckedFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in elements)
            {
                if (e == null || e.IsFolder || !e.IsChecked || string.IsNullOrEmpty(e.FullPath)) continue;
                string parentPath = GetParentPath(e.FullPath);
                while (!string.IsNullOrEmpty(parentPath))
                {
                    ancestorsWithCheckedFile.Add(parentPath);
                    parentPath = GetParentPath(parentPath);
                }
            }

            foreach (var e in elements)
            {
                if (e == null || !e.IsFolder || !e.IsChecked || string.IsNullOrEmpty(e.FullPath)) continue;
                bool hasOwnChange = e.Status == "M" || e.Status == "A" || e.Status == "?" ||
                                    e.Status == "D" || e.Status == "R" || e.Status == "!";
                if (!hasOwnChange && !ancestorsWithCheckedFile.Contains(e.FullPath))
                    e.IsChecked = false;
            }
        }

        private string NormalizeLockPath(string path) => SvnRunner.SanitizeSvnPath(path);

        public void CancelCurrentRefresh()
        {
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _disposed = true;
            Interlocked.Increment(ref _activeRefreshId);
            OnSelectionChanged = null;
            if (Current == this) Current = null;
            if (svnManager != null) svnManager.OnProjectChanged -= HandleProjectChanged;
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _cts, null));
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _projectSwitchDebounceCts, null));
        }

        private void RunOnMainThread(Action action)
        {
            if (action == null) return;
            UnityMainThreadDispatcher.Enqueue(action);
        }

        private static bool SameWorkingDir(string a, string b)
        {
            string na = (a ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            string nb = (b ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsProjectLoadedByManager(SVNManager manager, SVNProject project)
        {
            if (manager == null || project == null) return false;

            string projectDir = (project.workingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            if (projectDir.Length == 0) return false;

            return SameWorkingDir(projectDir, manager.WorkingDir) &&
                   SameWorkingDir(projectDir, manager.CurrentProject?.workingDir);
        }

        private async void HandleProjectChanged(SVNProject project)
        {
            if (_disposed || project == null || SVNLogBridge.IsShuttingDown) return;

            var manager = svnManager;
            if (manager == null) return;

            string normalizedNew = (project.workingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            string normalizedCurrent = (manager.WorkingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/');

            if (IsProjectLoadedByManager(manager, project))
            {
                // FIX: LoadProjectCore + InitializeActiveProject juz czyszcza dane
                // i robia RefreshStatus. Drugi refresh stad po 250 ms anulowal pierwszy
                // i skanowal caly projekt od zera, stad freeze przy przełączaniu.
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _projectSwitchDebounceCts, null));
                if (manager.ExpandedPaths != null)
                {
                    manager.ExpandedPaths.Clear();
                    manager.ExpandedPaths.Add(string.Empty);
                }
                return;
            }

            bool sameProjectAlreadyLoaded = !string.IsNullOrEmpty(normalizedNew) &&
                SameWorkingDir(normalizedNew, normalizedCurrent) &&
                _flatTreeData != null && _flatTreeData.Count > 0 && _lastFlatTreeFingerprint != null;

            if (sameProjectAlreadyLoaded)
            {
                SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _projectSwitchDebounceCts, null));
                if (manager.ExpandedPaths != null)
                {
                    manager.ExpandedPaths.Clear();
                    manager.ExpandedPaths.Add(string.Empty);
                }
                SVNLogBridge.LogLine($"<color={SVNColors.Dim}>[SVNStatus] Skipped redundant project-change.</color>");
                return;
            }

            var newDebounce = new CancellationTokenSource();
            var oldDebounce = Interlocked.Exchange(ref _projectSwitchDebounceCts, newDebounce);
            var debounceToken = newDebounce.Token;
            SVNShared.CancelAndDisposeLater(oldDebounce);

            try
            {
                // FIX: bez ConfigureAwait(false), mutacje managera i list zostaja na main thread.
                await Task.Delay(250, debounceToken);
                if (_disposed || SVNLogBridge.IsShuttingDown || Current != this) return;

                // FIX: w trakcie debounce mogl wejsc normalny LoadProject.
                // Wtedy refresh nalezy do InitializeActiveProject, nie do tego handlera.
                if (IsProjectLoadedByManager(manager, project)) return;

                CancelCurrentRefresh();
                if (manager.ExpandedPaths != null)
                {
                    manager.ExpandedPaths.Clear();
                    manager.ExpandedPaths.Add(string.Empty);
                }
                ClearCurrentData();
                ClearSVNTreeView();
                manager.WorkingDir = project.workingDir;
                manager.RepositoryUrl = project.repoUrl;
                manager.CurrentKey = project.privateKeyPath;

                await Task.Delay(50, debounceToken);
                if (_disposed || SVNLogBridge.IsShuttingDown || Current != this) return;

                await RefreshModifiedInternal();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[SVNStatus] Project switch failed: {ex}");
            }
        }

        public void ToggleFolderVisibility(SvnTreeElement folder)
        {
            if (folder == null) { Debug.LogError("[SVN Status] Toggle: folder is NULL"); return; }
            if (!folder.IsFolder) { SVNLogBridge.LogWarning($"[SVN Status] Toggle: '{folder.Name}' is not a folder"); return; }
            ToggleFolderVisibilityByPath(folder.FullPath);
        }

        public void ToggleFolderVisibilityByPath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return;
            HealTreeStatusTextsOnRender();

            var flatFolder = FindFolderByPath(_flatTreeData, fullPath);
            if (flatFolder == null)
            {
                SVNLogBridge.LogWarning($"[SVN Status] Toggle: folder '{fullPath}' not found.");
                return;
            }

            bool newExpanded = !flatFolder.IsExpanded;
            flatFolder.IsExpanded = newExpanded;

            if (svnManager != null)
            {
                if (newExpanded) svnManager.ExpandedPaths.Add(fullPath);
                else svnManager.ExpandedPaths.Remove(fullPath);
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            RecomputeDescendantVisibility(_flatTreeData, fullPath, newExpanded);
            long calcMs = sw.ElapsedMilliseconds;

            int visibleCount = 0;
            for (int i = 0; i < _flatTreeData.Count; i++)
                if (_flatTreeData[i] != null && _flatTreeData[i].IsVisible) visibleCount++;

            if (visibleCount > VisibleWarningThreshold)
                SVNLogBridge.LogWarning($"[SVN Tree] {visibleCount} visible — RefreshUI will be expensive (consider filtering).");

            sw.Restart();
            RefreshTreesIfVisible();
            long renderMs = sw.ElapsedMilliseconds;

            Debug.Log($"[SVN Tree Toggle] Folder='{fullPath}' | Expanded={newExpanded} | " +
                      $"Elements={_flatTreeData.Count} | Visible={visibleCount} | " +
                      $"Calc={calcMs}ms | Render(start)={renderMs}ms");
        }

        private static SvnTreeElement FindFolderByPath(List<SvnTreeElement> list, string fullPath)
        {
            if (list == null || list.Count == 0 || string.IsNullOrEmpty(fullPath)) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var e = list[i];
                if (e != null && e.IsFolder && !string.IsNullOrEmpty(e.FullPath) &&
                    string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                    return e;
            }
            return null;
        }

        private void RecomputeDescendantVisibility(List<SvnTreeElement> list, string folderPath, bool expanded)
        {
            if (list == null || list.Count == 0 || string.IsNullOrEmpty(folderPath)) return;

            // POPRAWKA: nie rob Replace na kazdym elemencie, tylko gdy jest backslash
            string normalizedFolder = folderPath.IndexOf('\\') >= 0 ? folderPath.Replace('\\', '/') : folderPath;
            if (normalizedFolder.EndsWith("/")) normalizedFolder = normalizedFolder.TrimEnd('/');
            string prefix = normalizedFolder + "/";

            var childrenVisible = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            childrenVisible[normalizedFolder] = expanded;

            for (int i = 0; i < list.Count; i++)
            {
                var element = list[i];
                if (element == null || string.IsNullOrEmpty(element.FullPath)) continue;

                string path = element.FullPath;
                if (path.IndexOf('\\') >= 0) path = path.Replace('\\', '/');
                if (path.EndsWith("/")) path = path.TrimEnd('/');
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                string parentPath = GetParentPath(path);
                if (!childrenVisible.TryGetValue(parentPath, out bool parentVisible))
                {
                    element.IsVisible = false;
                    if (element.IsFolder) childrenVisible[path] = false;
                    continue;
                }

                element.IsVisible = parentVisible;
                if (element.IsFolder)
                    childrenVisible[path] = parentVisible && element.IsExpanded;
            }
        }

        private void RefreshTreesIfVisible()
        {
            if (svnUI == null) return;

            if (_flatTreeData != null && _flatTreeData.Count > 0 &&
                svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
            {
                RenderFlatTree(_flatTreeData);
            }

            if (_commitTreeData != null && _commitTreeData.Count > 0 &&
                svnUI.SVNCommitTreeDisplay != null && svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy)
            {
                RenderCommitTree(_commitTreeData);
            }
        }

        public void ExpandAll()
        {
            HealTreeStatusTextsOnRender();
            if (_flatTreeData != null)
            {
                foreach (var item in _flatTreeData) { if (item == null) continue; if (item.IsFolder) item.IsExpanded = true; item.IsVisible = true; }
                if (svnUI != null && svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
                    RenderFlatTree(_flatTreeData);
            }
            if (_commitTreeData != null)
            {
                foreach (var item in _commitTreeData) { if (item == null) continue; if (item.IsFolder) item.IsExpanded = true; item.IsVisible = true; }
                if (svnUI != null && svnUI.SVNCommitTreeDisplay != null && svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy)
                    RenderCommitTree(_commitTreeData);
            }
            SyncExpandedPathsFromTree();
        }

        public void CollapseAll()
        {
            HealTreeStatusTextsOnRender();
            if (_flatTreeData != null)
            {
                foreach (var item in _flatTreeData) { if (item == null) continue; if (item.IsFolder) item.IsExpanded = false; item.IsVisible = (item.Depth <= 1); }
                if (svnUI != null && svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
                    RenderFlatTree(_flatTreeData);
            }
            if (_commitTreeData != null)
            {
                foreach (var item in _commitTreeData) { if (item == null) continue; if (item.IsFolder) item.IsExpanded = false; item.IsVisible = (item.Depth <= 1); }
                if (svnUI != null && svnUI.SVNCommitTreeDisplay != null && svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy)
                    RenderCommitTree(_commitTreeData);
            }
            if (svnManager != null) { svnManager.ExpandedPaths.Clear(); svnManager.ExpandedPaths.Add(""); }
        }

        private string GetParentPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            int lastSlash = path.LastIndexOf('/');
            return lastSlash > 0 ? path.Substring(0, lastSlash) : "";
        }

        public async Task RefreshAfterAction()
        {
            ClearLockCache();
            SVNIgnore.InvalidateSvnRulesCache();
            await ExecuteRefreshWithAutoExpand(force: true);
        }

        public async void ShowOnlyModified()
        {
            try { await RefreshModifiedInternal(); }
            catch (OperationCanceledException) { }
            catch (Exception e) { SVNLogBridge.LogErrorToOutput($"[SVN] Error: {e.Message}"); }
        }

        public async Task RefreshModifiedInternal()
        {
            bool hasCache = _flatTreeData != null && _flatTreeData.Count > 0;
            if (!hasCache)
            {
                RunOnMainThread(() =>
                {
                    if (svnUI != null && svnUI.TreeDisplay != null) svnUI.TreeDisplay.text = "Refreshing...";
                    if (svnUI != null && svnUI.CommitTreeDisplay != null) svnUI.CommitTreeDisplay.text = "Refreshing...";
                });
            }
            await ExecuteRefreshWithAutoExpand(force: true);
        }

        public async Task ExecuteRefreshWithAutoExpand(bool force = false)
        {
            if (_disposed || SVNLogBridge.IsShuttingDown) return;

            int myId = Interlocked.Increment(ref _activeRefreshId);
            var newCts = new CancellationTokenSource();
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _cts, newCts));
            CancellationToken token = newCts.Token;

            IsProcessing = true;
            string expectedWorkingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(expectedWorkingDir))
            {
                if (Volatile.Read(ref _activeRefreshId) == myId) IsProcessing = false;
                return;
            }

            try
            {
                var expandedPaths = CaptureExpandedPaths();
                CommitExpandedPaths(expandedPaths);

                var previousSelectionStates = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                if (_flatTreeData != null)
                    foreach (var e in _flatTreeData)
                        if (e != null && !string.IsNullOrEmpty(e.FullPath)) previousSelectionStates[e.FullPath] = e.IsChecked;

                bool hasCache = _flatTreeData != null && _flatTreeData.Count > 0;
                WriteTreeStatus(myId,
                    hasCache ? null : "Scanning local changes...",
                    hasCache ? null : "Refreshing commit list...",
                    clearTreeViews: !hasCache);

                await Task.Yield();
                token.ThrowIfCancellationRequested();

                string root = expectedWorkingDir;

                // FIX: drzewo czeka TYLKO na lokalny status. Locki (status -u,
                // zdalny) i ochrona (propget -R, caly WC) nie blokuja renderu:
                // z cache ida od razu, swieze dochodza w tle po renderze.
                Dictionary<string, SvnChangeInfo> statusDict = null;
                Dictionary<string, (string status, string size)> legacyStatusDict = null;

                await Task.Run(async () =>
                {
                    statusDict = await GetChangesDictionaryAsync(root, ShowUnversionedFiles, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    var ignoreModule = svnManager?.GetModule<SVNIgnore>();
                    if (ignoreModule != null && statusDict != null && statusDict.Count > 0)
                        ignoreModule.FilterOutLocallyIgnored(statusDict);

                    if (statusDict != null)
                    {
                        legacyStatusDict = new Dictionary<string, (string status, string size)>(statusDict.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (var kvp in statusDict)
                        {
                            string sizeStr = (kvp.Value.Size == "FILE" && kvp.Value.Bytes > 0) ? SvnPathUtils.FormatBytes(kvp.Value.Bytes) : string.Empty;
                            legacyStatusDict[kvp.Key] = (kvp.Value.Status, sizeStr);
                        }
                    }
                }, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                if (SVNLogBridge.IsShuttingDown) return;

                if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir))
                {
                    SVNLogBridge.LogToOutput("<color=#8B0000>>[SVN]</color> Project changed during refresh — discarding.");
                    WriteTreeStatus(myId, "", "");
                    return;
                }

                if (statusDict == null || statusDict.Count == 0)
                {
                    RunOnMainThread(() =>
                    {
                        if (_disposed || Volatile.Read(ref _activeRefreshId) != myId || SVNLogBridge.IsShuttingDown) return;
                        _isCurrentViewIgnored = false;
                        ShowEmptyState();
                    });
                    return;
                }

                WriteTreeStatus(myId, "", "");

                var buildResult = await Task.Run(() => BuildFlatTreeStructureText(root, statusDict, previousSelectionStates), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir)) return;

                var newCommitData = await Task.Run(() => BuildCommitView(buildResult.Elements), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir)) return;

                RestoreExpandedPaths(buildResult.Elements, expandedPaths);
                RestoreExpandedPaths(newCommitData, expandedPaths);

                bool hasCachedLocks = TryGetCachedLocks(root, out var cachedLocks);
                if (hasCachedLocks && cachedLocks.Count > 0)
                    ApplyLockColors(buildResult.Elements, cachedLocks);

                bool hasCachedProtection = TryGetCachedProtectedPaths(root, out var cachedProtection);
                if (hasCachedProtection)
                    ApplyProtectionFlags(buildResult.Elements, cachedProtection);

                var localFlatData = buildResult.Elements;
                var localCommitData = newCommitData;
                long localTotalBytes = 0;
                foreach (var e in localFlatData)
                    if (e != null && e.IsChecked && !e.IsFolder && e.Status != "D" && e.Status != "!")
                        localTotalBytes += e.Bytes;
                var localStats = CalculateStats(statusDict);
                string newFingerprint = BuildFlatTreeFingerprint(localFlatData);

                RunOnMainThread(() =>
                {
                    if (_disposed || Volatile.Read(ref _activeRefreshId) != myId || SVNLogBridge.IsShuttingDown) return;
                    if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir)) return;
                    _isCurrentViewIgnored = false;

                    if (svnUI != null && svnUI.TreeDisplay != null) svnUI.TreeDisplay.text = "";
                    if (svnUI != null && svnUI.CommitTreeDisplay != null) svnUI.CommitTreeDisplay.text = "";
                    if (legacyStatusDict != null && svnManager != null) svnManager.SetCurrentStatus(legacyStatusDict);

                    bool unchanged = false;
                    if (!_viewWasCleared && _flatTreeData != null && _flatTreeData.Count > 0)
                        unchanged = newFingerprint == BuildFlatTreeFingerprint(_flatTreeData);

                    _viewWasCleared = false;
                    _lastFlatTreeFingerprint = newFingerprint;
                    _flatTreeData = localFlatData;
                    _commitTreeData = localCommitData;
                    totalCommitBytes = localTotalBytes;

                    if (unchanged)
                    {
                        UpdateAllStatisticsUI(localStats, _isCurrentViewIgnored);
                        return;
                    }

                    if (svnUI != null && svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
                        RenderFlatTree(localFlatData);

                    UpdateSelectedSizeDisplay();
                    UpdateAllStatisticsUI(localStats, _isCurrentViewIgnored);

                    // FIX: drugi RefreshUI w osobnej akcji dispatchera,
                    // nie w tej samej klatce co flat tree.
                    if (svnUI != null && svnUI.SVNCommitTreeDisplay != null && svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy)
                    {
                        RunOnMainThread(() =>
                        {
                            if (_disposed || Volatile.Read(ref _activeRefreshId) != myId || SVNLogBridge.IsShuttingDown) return;
                            if (_isCurrentViewIgnored || !ReferenceEquals(_commitTreeData, localCommitData)) return;
                            if (svnUI?.SVNCommitTreeDisplay == null || !svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy) return;
                            RenderCommitTree(localCommitData);
                        });
                    }
                });

                if (!hasCachedProtection)
                    _ = ApplyProtectionInBackgroundAsync(myId, root, token);
            }
            catch (OperationCanceledException) { WriteTreeStatus(myId, "", ""); }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogErrorToOutput($"Refresh Error: {ex}");
                    WriteTreeStatus(myId, "<color=red>Error during scan. Press Refresh.</color>", "");
                }
            }
            finally
            {
                if (Volatile.Read(ref _activeRefreshId) == myId) IsProcessing = false;
            }
        }

        private void ShowEmptyState()
        {
            // FIX: przypisanie nowych list zamiast Clear(), stare snapshoty
            // enumerowane na watkach tla nie wywalaja sie na modyfikacji kolekcji.
            _flatTreeData = new List<SvnTreeElement>();
            _commitTreeData = new List<SvnTreeElement>();
            totalCommitBytes = 0;
            _viewWasCleared = true;
            if (svnUI != null)
            {
                svnUI.SvnTreeView?.ClearView();
                svnUI.SVNCommitTreeDisplay?.ClearView();
                if (svnUI.TreeDisplay != null) svnUI.TreeDisplay.text = "<i>No changes detected.</i>";
                if (svnUI.CommitTreeDisplay != null) svnUI.CommitTreeDisplay.text = "<i>Nothing to commit.</i>";
            }
            if (svnManager != null)
                svnManager.SetCurrentStatus(new Dictionary<string, (string status, string size)>(StringComparer.OrdinalIgnoreCase));
            _lastFlatTreeFingerprint = null;
            UpdateSelectedSizeDisplay();
            UpdateAllStatisticsUI(new SvnStats(), _isCurrentViewIgnored);
        }

        public void RefreshVisibleUIOnly()
        {
            if (_disposed || svnUI == null) return;
            HealTreeStatusTextsOnRender();
            if (svnUI != null && svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
                RenderFlatTree(_flatTreeData);
            bool commitPanelVisible = svnUI.SVNCommitTreeDisplay != null && svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy;
            if (commitPanelVisible)
            {
                if (_isCurrentViewIgnored || _commitTreeData == null || _commitTreeData.Count == 0)
                    svnUI.SVNCommitTreeDisplay.ClearView();
                else
                    RenderCommitTree(_commitTreeData);
            }
        }

        public void ClearCurrentData()
        {
            RunOnMainThread(() =>
            {
                _flatTreeData = new List<SvnTreeElement>();
                _commitTreeData = new List<SvnTreeElement>();
                if (svnManager != null)
                    svnManager.SetCurrentStatus(new Dictionary<string, (string status, string size)>(StringComparer.OrdinalIgnoreCase));
                totalCommitBytes = 0;
                _lastFlatTreeFingerprint = null;
                _viewWasCleared = true;
            });
        }

        public void ClearSVNTreeView()
        {
            RunOnMainThread(() =>
            {
                if (svnUI?.SVNTreeViews != null)
                    foreach (var svnTreeView in svnUI.SVNTreeViews) svnTreeView?.ClearView();
                _lastFlatTreeFingerprint = null;
                _viewWasCleared = true;
            });
        }

        private SvnStats CalculateStats(Dictionary<string, SvnChangeInfo> statusDict)
        {
            SvnStats stats = new SvnStats();
            if (statusDict == null) return stats;

            foreach (var item in statusDict.Values)
            {
                bool isFolder = item.Size == "DIR";
                string s = item.Status;
                if (isFolder)
                {
                    stats.FolderCount++;
                    switch (s)
                    {
                        case "?": stats.NewFilesCount++; break;
                        case "A": stats.AddedCount++; break;
                        case "D":
                        case "!": stats.DeletedCount++; break;
                        case "C": stats.ConflictsCount++; break;
                        case "R": stats.ReplacedCount++; break;
                        case "~": stats.ObstructedCount++; break;
                        case "M": stats.ModifiedCount++; break;
                    }
                    continue;
                }
                stats.FileCount++;
                switch (s)
                {
                    case "M": stats.ModifiedCount++; break;
                    case "A": stats.AddedCount++; break;
                    case "?": stats.NewFilesCount++; break;
                    case "D":
                    case "!": stats.DeletedCount++; break;
                    case "C": stats.ConflictsCount++; break;
                    case "R": stats.ReplacedCount++; break;
                    case "~": stats.ObstructedCount++; break;
                }
            }
            return stats;
        }

        private List<SvnTreeElement> BuildCommitView(List<SvnTreeElement> source)
        {
            if (source == null) return new List<SvnTreeElement>();
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var element in source)
            {
                if (element == null || string.IsNullOrEmpty(element.FullPath)) continue;
                bool isRoot = element.FullPath == ".svn-root" || element.FullPath == ".";
                bool isCommitable = isRoot || (!string.IsNullOrWhiteSpace(element.Status) && element.Status != " " && element.Status != "DIR");
                if (!isCommitable) continue;
                string current = element.FullPath;
                while (!string.IsNullOrEmpty(current)) { visible.Add(current); current = GetParentPath(current); }
            }

            var result = new List<SvnTreeElement>(visible.Count);
            foreach (var e in source)
                if (e != null && !string.IsNullOrEmpty(e.FullPath) && visible.Contains(e.FullPath)) result.Add(e);
            return result;
        }

        private (List<SvnTreeElement> Elements, long TotalBytes) BuildFlatTreeStructureText(
            string root, Dictionary<string, SvnChangeInfo> statusDict, Dictionary<string, bool> previousSelectionStates)
        {
            if (statusDict == null) return (new List<SvnTreeElement>(), 0);
            bool hasRootChange = statusDict.ContainsKey(".");
            int estimatedCount = statusDict.Count * 2;

            var elements = new List<SvnTreeElement>(estimatedCount);
            // FIX: Windows nie rozroznia wielkosci liter, rodzic "Assets" i "assets" to ten sam folder.
            var existingPaths = new HashSet<string>(estimatedCount, StringComparer.OrdinalIgnoreCase);
            var pathToIndex = new Dictionary<string, int>(estimatedCount, StringComparer.OrdinalIgnoreCase);

            var sortedPaths = new List<string>(statusDict.Keys);
            sortedPaths.Sort(StringComparer.OrdinalIgnoreCase);

            long localTotalBytes = 0;

            if (hasRootChange)
            {
                var rootInfo = statusDict["."];
                pathToIndex[".svn-root"] = 0;
                elements.Add(new SvnTreeElement
                {
                    FullPath = ".svn-root",
                    Name = "[Repository Root Change]",
                    Depth = 0,
                    Status = rootInfo.Status,
                    IsFolder = true,
                    IsCommitDelegate = true,
                    IsChecked = previousSelectionStates != null &&
                                previousSelectionStates.TryGetValue(".svn-root", out bool previousRootChecked) &&
                                previousRootChecked,
                    IsCheckable = true,
                    IsExpanded = true,
                    IsVisible = true,
                    Size = "",
                    Bytes = 0
                });
                existingPaths.Add(".");
            }

            foreach (var relPath in sortedPaths)
            {
                if (relPath == ".") continue;

                string normalizedPath = SvnRunner.SanitizeSvnPath(relPath);
                if (!string.IsNullOrEmpty(normalizedPath)) normalizedPath = normalizedPath.Replace('\\', '/').Trim();

                string[] parts = normalizedPath.Split('/');
                string currentPath = "";

                // POPRAWKA: jeden TryGetValue na sciezke, zamiast 2-3 w petli po czesciach
                statusDict.TryGetValue(relPath, out var relInfo);
                bool relIsDir = relInfo.Size == "DIR";

                for (int i = 0; i < parts.Length; i++)
                {
                    string partName = parts[i];
                    if (string.IsNullOrEmpty(partName)) continue;

                    currentPath = string.IsNullOrEmpty(currentPath) ? partName : currentPath + "/" + partName;
                    if (!existingPaths.Add(currentPath)) continue;

                    bool isLastPart = (i == parts.Length - 1);
                    bool isActuallyFolder = !isLastPart || relIsDir;

                    string displayStatus = " ";
                    if (isLastPart) { displayStatus = relInfo.Status; }
                    else if (isActuallyFolder)
                    {
                        if (statusDict.TryGetValue(currentPath, out var folderInfo)) displayStatus = folderInfo.Status;
                        else displayStatus = "DIR";
                    }

                    string fileSize = "";
                    long bytes = 0;
                    if (ENABLE_FILE_SIZES && !isActuallyFolder && isLastPart)
                    { bytes = relInfo.Bytes; fileSize = FormatSize(bytes); }

                    bool isCommitableStatus = displayStatus == "M" || displayStatus == "A" || displayStatus == "?" ||
                                              displayStatus == "D" || displayStatus == "!" || displayStatus == "R";
                    bool isChecked = false;
                    if (isCommitableStatus &&
                        previousSelectionStates != null &&
                        previousSelectionStates.TryGetValue(currentPath, out bool previousChecked))
                    {
                        isChecked = previousChecked;
                    }

                    bool isCheckable = displayStatus != "C" && displayStatus != "~";
                    if (!isCheckable) isChecked = false;
                    if (isChecked && !isActuallyFolder && isLastPart) localTotalBytes += bytes;

                    pathToIndex[currentPath] = elements.Count;
                    elements.Add(new SvnTreeElement
                    {
                        FullPath = currentPath,
                        Name = partName,
                        Depth = i + 1,
                        Status = displayStatus,
                        IsFolder = isActuallyFolder,
                        IsChecked = isChecked,
                        IsCheckable = isCheckable,
                        IsExpanded = false,
                        IsVisible = true,
                        Size = fileSize,
                        LockedByMe = false,
                        LockedByOther = false,
                        Bytes = (isActuallyFolder || !ENABLE_FILE_SIZES || !isLastPart) ? 0 : bytes
                    });
                }
            }

            // FIX: rodzic bez wlasnej zmiany jest zaznaczony tylko, gdy wszystkie
            // zaznaczalne dzieci sa zaznaczone. Wczesniej jedno dziecko zaznaczalo
            // rodzica, a kontroler wiersza odznaczal go przy czesciowym zaznaczeniu.
            var descendantChecked = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var descendantTotal = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = elements.Count - 1; i >= 0; i--)
            {
                var el = elements[i];
                if (el == null || string.IsNullOrEmpty(el.FullPath)) continue;

                bool hasOwnChange = el.Status == "M" || el.Status == "A" || el.Status == "?" ||
                                    el.Status == "D" || el.Status == "R" || el.Status == "!";

                if (el.IsFolder)
                {
                    descendantTotal.TryGetValue(el.FullPath, out int total);
                    descendantChecked.TryGetValue(el.FullPath, out int checkedCount);

                    if (!el.IsCheckable) el.IsChecked = false;
                    else if (total > 0 && checkedCount == total) el.IsChecked = true;
                    else if (total > 0 && checkedCount > 0) el.IsChecked = hasOwnChange;
                    else if (total > 0 && !hasOwnChange) el.IsChecked = false;
                }

                bool countable = el.IsCheckable && (!el.IsFolder || hasOwnChange);
                if (!countable) continue;

                string parentPath = GetParentPath(el.FullPath);
                while (!string.IsNullOrEmpty(parentPath))
                {
                    descendantTotal.TryGetValue(parentPath, out int totalSoFar);
                    descendantTotal[parentPath] = totalSoFar + 1;
                    if (el.IsChecked)
                    {
                        descendantChecked.TryGetValue(parentPath, out int checkedSoFar);
                        descendantChecked[parentPath] = checkedSoFar + 1;
                    }
                    parentPath = GetParentPath(parentPath);
                }
            }

            return (elements, localTotalBytes);
        }

        public void UpdateSelectedSizeDisplay()
        {
            if (svnUI == null || svnUI.CommitSizeText == null) return;
            if (_flatTreeData == null || _flatTreeData.Count == 0)
            {
                svnUI.CommitSizeText.text = "Total Commit Size: <color=#FFFF00>0 B</color>";
                return;
            }

            long selectedBytes = 0;
            foreach (var element in _flatTreeData)
            {
                if (element == null || !element.IsChecked || element.IsFolder || element.Status == "!" || element.Status == "D") continue;
                selectedBytes += element.Bytes;
            }
            totalCommitBytes = selectedBytes;
            svnUI.CommitSizeText.text = $"Total Commit Size: <color=#FFFF00>{FormatSize(selectedBytes)}</color>";
        }

        private HashSet<string> CaptureExpandedPaths()
        {
            var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_flatTreeData != null)
                foreach (var e in _flatTreeData)
                    if (e != null && e.IsFolder && e.IsExpanded && !string.IsNullOrEmpty(e.FullPath)) expanded.Add(e.FullPath);

            if (expanded.Count == 0 && svnManager?.ExpandedPaths != null)
                foreach (var p in svnManager.ExpandedPaths)
                    if (!string.IsNullOrEmpty(p)) expanded.Add(p);

            return expanded;
        }

        private void CommitExpandedPaths(HashSet<string> expanded)
        {
            if (svnManager?.ExpandedPaths == null || expanded == null) return;
            svnManager.ExpandedPaths.Clear();
            foreach (var p in expanded) svnManager.ExpandedPaths.Add(p);
            svnManager.ExpandedPaths.Add("");
        }

        private void RestoreExpandedPaths(List<SvnTreeElement> elements, HashSet<string> expanded)
        {
            if (elements == null || elements.Count == 0) return;
            expanded ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var e in elements)
            {
                if (e == null || !e.IsFolder) continue;
                e.IsExpanded = !string.IsNullOrEmpty(e.FullPath) && expanded.Contains(e.FullPath);
            }

            var byPath = new Dictionary<string, SvnTreeElement>(elements.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var e in elements)
                if (e != null && !string.IsNullOrEmpty(e.FullPath)) byPath[e.FullPath] = e;

            foreach (var e in elements)
            {
                if (e == null) continue;
                if (e.Depth <= 1) { e.IsVisible = true; continue; }

                string parentPath = GetParentPath(e.FullPath);
                bool visible = true;
                while (!string.IsNullOrEmpty(parentPath))
                {
                    if (!byPath.TryGetValue(parentPath, out var parent) || !parent.IsExpanded) { visible = false; break; }
                    parentPath = GetParentPath(parentPath);
                }
                e.IsVisible = visible;
            }
        }

        private void SyncExpandedPathsFromTree()
        {
            if (svnManager?.ExpandedPaths == null) return;
            svnManager.ExpandedPaths.Clear();
            svnManager.ExpandedPaths.Add("");
            if (_flatTreeData == null) return;
            foreach (var e in _flatTreeData)
                if (e != null && e.IsFolder && e.IsExpanded && !string.IsNullOrEmpty(e.FullPath)) svnManager.ExpandedPaths.Add(e.FullPath);
        }

        public async void ShowOnlyIgnored()
        {
            try { await RefreshIgnoredInternal(); }
            catch (OperationCanceledException) { }
            catch (Exception e) { SVNLogBridge.LogErrorToOutput($"[SVN] Error ignored view: {e.Message}"); }
        }

        public async Task RefreshIgnoredInternal()
        {
            if (_disposed || SVNLogBridge.IsShuttingDown) return;
            int myId = Interlocked.Increment(ref _activeRefreshId);
            var newCts = new CancellationTokenSource();
            SVNShared.CancelAndDisposeLater(Interlocked.Exchange(ref _cts, newCts));
            CancellationToken token = newCts.Token;

            IsProcessing = true;
            string expectedWorkingDir = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(expectedWorkingDir))
            {
                if (Volatile.Read(ref _activeRefreshId) == myId) IsProcessing = false;
                return;
            }

            ClearSVNTreeView();
            WriteTreeStatus(myId, "Scanning ignored files...", null, clearTreeViews: true);

            try
            {
                string root = expectedWorkingDir;
                var ignoreModule = svnManager.GetModule<SVNIgnore>();
                if (ignoreModule == null)
                {
                    SVNLogBridge.LogErrorToOutput("[SVNStatus] SVNIgnore unavailable.");
                    WriteTreeStatus(myId, "<color=red>Ignored view unavailable.</color>", null);
                    return;
                }

                var ignoredDict = await ignoreModule.GetIgnoredOnlyAsync(root, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir)) return;

                if (ignoredDict == null || ignoredDict.Count == 0)
                {
                    RunOnMainThread(() =>
                    {
                        if (_disposed || Volatile.Read(ref _activeRefreshId) != myId) return;
                        _flatTreeData = new List<SvnTreeElement>();
                        _commitTreeData = null;
                        _isCurrentViewIgnored = true;
                        _lastFlatTreeFingerprint = null;
                        _viewWasCleared = true;
                        svnUI.SvnTreeView?.ClearView();
                        svnUI.SVNCommitTreeDisplay?.ClearView();
                        if (svnUI != null && svnUI.TreeDisplay != null) svnUI.TreeDisplay.text = "<i>No ignored files.</i>";
                        totalCommitBytes = 0;
                        UpdateSelectedSizeDisplay();
                        UpdateAllStatisticsUI(new SvnStats(), isIgnoredView: true);
                    });
                    return;
                }

                var localFlatData = await Task.Run(() =>
                {
                    var statusDict = new Dictionary<string, SvnChangeInfo>(ignoredDict.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var kvp in ignoredDict)
                        statusDict[kvp.Key] = new SvnChangeInfo { Status = kvp.Value.status, Size = kvp.Value.size, Bytes = 0, Exists = true };
                    return BuildFlatTreeStructureText(root, statusDict, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)).Elements;
                }, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir)) return;

                var stats = CalculateIgnoredStats(ignoredDict);
                string newFingerprint = BuildFlatTreeFingerprint(localFlatData);

                RunOnMainThread(() =>
                {
                    if (_disposed || Volatile.Read(ref _activeRefreshId) != myId) return;
                    if (!SameWorkingDir(svnManager?.WorkingDir, expectedWorkingDir)) return;
                    if (svnUI != null && svnUI.TreeDisplay != null) svnUI.TreeDisplay.text = "";

                    string currentFingerprint = (_flatTreeData != null && _flatTreeData.Count > 0)
                        ? BuildFlatTreeFingerprint(_flatTreeData) : null;
                    if (!_viewWasCleared && newFingerprint == currentFingerprint)
                    {
                        _viewWasCleared = false;
                        _lastFlatTreeFingerprint = newFingerprint;
                        _flatTreeData = localFlatData;
                        _commitTreeData = null;
                        totalCommitBytes = 0;
                        _isCurrentViewIgnored = true;
                        UpdateSelectedSizeDisplay();
                        UpdateAllStatisticsUI(stats, isIgnoredView: true);
                        return;
                    }

                    _viewWasCleared = false;
                    _lastFlatTreeFingerprint = newFingerprint;
                    _flatTreeData = localFlatData;
                    _commitTreeData = null;
                    totalCommitBytes = 0;
                    _isCurrentViewIgnored = true;

                    if (svnUI != null && svnUI.SvnTreeView != null && svnUI.SvnTreeView.gameObject.activeInHierarchy)
                        RenderFlatTree(localFlatData);

                    svnUI.SVNCommitTreeDisplay?.ClearView();
                    UpdateSelectedSizeDisplay();
                    UpdateAllStatisticsUI(stats, isIgnoredView: true);
                });
            }
            catch (OperationCanceledException) { WriteTreeStatus(myId, "", null); }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogErrorToOutput($"Ignored refresh error: {ex}");
                    WriteTreeStatus(myId, "<color=red>Ignored view error. Press Refresh.</color>", null);
                }
            }
            finally
            {
                if (Volatile.Read(ref _activeRefreshId) == myId) IsProcessing = false;
            }
        }

        public void RenderCommitTreeIfNeeded()
        {
            if (svnUI?.SVNCommitTreeDisplay == null) return;
            RunOnMainThread(() =>
            {
                if (_disposed || svnUI?.SVNCommitTreeDisplay == null) return;
                if (!svnUI.SVNCommitTreeDisplay.gameObject.activeInHierarchy) return;
                if (_isCurrentViewIgnored) { svnUI.SVNCommitTreeDisplay.ClearView(); UpdateSelectedSizeDisplay(); return; }
                if (_commitTreeData == null || _commitTreeData.Count == 0) { svnUI.SVNCommitTreeDisplay.ClearView(); UpdateSelectedSizeDisplay(); return; }

                RenderCommitTree(_commitTreeData);
                UpdateSelectedSizeDisplay();
            });
        }

        private static SvnStats CalculateIgnoredStats(Dictionary<string, (string status, string size)> ignoredDict)
        {
            var stats = new SvnStats();
            if (ignoredDict == null) return stats;
            foreach (var item in ignoredDict.Values)
            {
                if (item.size == "DIR") stats.IgnoredFolderCount++;
                else stats.IgnoredFileCount++;
                stats.IgnoredCount++;
            }
            return stats;
        }

        public void ClearTreeAndCache()
        {
            ClearLockCache();
            RunOnMainThread(() =>
            {
                _flatTreeData = new List<SvnTreeElement>();
                _commitTreeData = new List<SvnTreeElement>();
                totalCommitBytes = 0;
                _lastFlatTreeFingerprint = null;
                _viewWasCleared = true;
                if (svnManager != null)
                    svnManager.SetCurrentStatus(new Dictionary<string, (string status, string size)>(StringComparer.OrdinalIgnoreCase));
                svnUI?.SvnTreeView?.ClearView();
                svnUI?.SVNCommitTreeDisplay?.ClearView();
                if (svnUI?.TreeDisplay != null) svnUI.TreeDisplay.text = "";
                if (svnUI?.CommitTreeDisplay != null) svnUI.CommitTreeDisplay.text = "";
            });
        }

        public bool HasFreshLockCache(string root) => TryGetCachedLocks(root, out _);

        private bool TryGetCachedLocks(string root, out Dictionary<string, SVNLockDetails> locks)
        {
            locks = null;
            if (string.IsNullOrEmpty(root)) return false;

            string cacheKey = root.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(cacheKey)) cacheKey = root;

            lock (_cacheLock)
            {
                if (_lockCacheMap.TryGetValue(cacheKey, out var cached) &&
                    (DateTime.UtcNow - cached.time) < LockCacheDuration)
                {
                    locks = new Dictionary<string, SVNLockDetails>(cached.data, StringComparer.OrdinalIgnoreCase);
                    return true;
                }
            }
            return false;
        }

        private bool TryGetCachedProtectedPaths(string root, out HashSet<string> paths)
        {
            paths = null;
            if (string.IsNullOrEmpty(root)) return false;

            string cacheKey = root.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(cacheKey)) cacheKey = root;

            lock (_protectionCacheLock)
            {
                if (_protectionCacheMap.TryGetValue(cacheKey, out var cached) &&
                    (DateTime.UtcNow - cached.time) < ProtectionCacheDuration)
                {
                    paths = new HashSet<string>(cached.data, StringComparer.OrdinalIgnoreCase);
                    return true;
                }
            }
            return false;
        }

        // FIX: ochrona dochodzi po renderze. Wczesniej blad propget wywalal
        // caly refresh i drzewo w ogole sie nie pokazywalo.
        private async Task ApplyProtectionInBackgroundAsync(int refreshId, string root, CancellationToken token)
        {
            try
            {
                var prot = await SafeGetProtectedPathsAsync(root, token).ConfigureAwait(false);
                if (prot == null || token.IsCancellationRequested) return;

                RunOnMainThread(() =>
                {
                    if (_disposed || Volatile.Read(ref _activeRefreshId) != refreshId) return;
                    if (!SameWorkingDir(svnManager?.WorkingDir, root)) return;
                    if (_flatTreeData == null || _flatTreeData.Count == 0) return;

                    ApplyProtectionFlags(_flatTreeData, prot);
                    RefreshVisibleUIOnly();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[SVNStatus] Protection background fetch failed: {ex.Message}");
            }
        }
    }
}
