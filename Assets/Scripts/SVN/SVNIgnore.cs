using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using UnityEngine;

namespace SVN.Core
{
    public class SVNIgnore : SVNBase
    {
        private const int MaxRegexCacheEntries = 2048;

        private readonly List<string> _cachedIgnoreRules = new List<string>();
        private readonly object _cacheLock = new object();
        private bool _rulesLoadAttempted;
        private int _processingFlag;
        private int _ownsProcessing;

        private static readonly Dictionary<string, Regex> _regexCache =
            new Dictionary<string, Regex>(StringComparer.Ordinal);
        private static readonly LinkedList<string> _regexCacheOrder = new LinkedList<string>();
        private static readonly object _regexCacheLock = new object();

        private float _lastDeletePropertyClickTime = -10f;

        private static readonly Dictionary<string, (DateTime time, List<string> rules)> _svnRulesCache =
            new Dictionary<string, (DateTime, List<string>)>(StringComparer.OrdinalIgnoreCase);
        private static readonly object _svnRulesCacheLock = new object();
        private static readonly TimeSpan SvnRulesCacheTtl = TimeSpan.FromSeconds(30);
        private string _cachedIgnoreRulesRoot;

        private static readonly char[] NewLineChars = new[] { '\n', '\r' };

        public SVNIgnore(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!string.IsNullOrEmpty(manager?.WorkingDir))
            {
                try { LoadIgnoreRulesFromFile(manager.WorkingDir); }
                catch (Exception ex) { SVNLogBridge.LogToOutput($"[SVN] Preload rules failed: {EscapeForTMP(ex.Message)}"); }
            }
        }

        private bool EnsureRulesLoaded()
        {
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
                return false;

            string rootKey;
            try
            {
                rootKey = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/');
            }
            catch { return false; }

            bool needsLoad;
            lock (_cacheLock)
            {
                needsLoad = !_rulesLoadAttempted ||
                    !string.Equals(_cachedIgnoreRulesRoot, rootKey, StringComparison.OrdinalIgnoreCase);
            }

            if (needsLoad)
            {
                try { LoadIgnoreRulesFromFile(rootKey); }
                catch (Exception ex) { SVNLogBridge.LogToOutput($"[SVN] EnsureRulesLoaded failed: {EscapeForTMP(ex.Message)}"); }
            }

            lock (_cacheLock)
            {
                return _rulesLoadAttempted &&
                    string.Equals(_cachedIgnoreRulesRoot, rootKey, StringComparison.OrdinalIgnoreCase) &&
                    _cachedIgnoreRules.Count > 0;
            }
        }

        private bool TryEnterProcessing()
        {
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1) return false;
            Interlocked.Exchange(ref _ownsProcessing, 1);
            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            if (Interlocked.Exchange(ref _ownsProcessing, 0) == 1)
                IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        private void PostUI(Action action)
        {
            if (action == null || SVNLogBridge.IsShuttingDown) return;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (SVNLogBridge.IsShuttingDown) return;
                action();
            });
        }

        private void SafeFireAndForget(Func<Task> operation)
        {
            if (operation == null || SVNLogBridge.IsShuttingDown) return;
            _ = FireAndForget(operation);
        }

        private async Task FireAndForget(Func<Task> operation)
        {
            try { await operation().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                PostUI(() => SVNLogBridge.LogErrorToOutput($"[SVN] Unhandled: {EscapeForTMP(ex.Message)}"));
            }
        }

        private void TriggerStatusRefresh()
        {
            var statusModule = svnManager?.GetModule<SVNStatus>();
            if (statusModule != null) statusModule.ShowOnlyModified();
        }

        public static void InvalidateSvnRulesCache()
        {
            lock (_svnRulesCacheLock) { _svnRulesCache.Clear(); }
        }

        public void RefreshIgnoredPanel() => SafeFireAndForget(() => RefreshIgnoredPanelAsync());
        public void OpenIgnoredFilesInEditor() => SafeFireAndForget(() => OpenIgnoredFilesInEditorAsync());
        public void PushLocalRulesToSvn() => SafeFireAndForget(() => PushLocalRulesToSvnAsync());
        public void ReloadIgnoreRules() => SafeFireAndForget(() => ReloadIgnoreRulesAsync());

        public void DeleteSvnGlobalIgnoreProperty()
        {
            float clickTime = Time.unscaledTime;
            if (!ConfirmAction(clickTime, ref _lastDeletePropertyClickTime,
                $"<color={SVNColors.Warning}><b>[Delete Property]</b></color> This will remove 'svn:global-ignores' from SVN.\n" +
                "Press the button again within <b>5 seconds</b> to confirm."))
                return;
            SafeFireAndForget(() => DeleteSvnGlobalIgnorePropertyAsync());
        }

        private async Task DeleteSvnGlobalIgnorePropertyAsync()
        {
            if (!TryEnterProcessing()) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            CancellationToken token = cts.Token;
            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root))
                {
                    PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error:</color> Working directory not set!"));
                    return;
                }
                bool success = await RunPropDelAsync("svn:global-ignores", root, token).ConfigureAwait(false);
                if (success)
                {
                    InvalidateSvnRulesCache();
                    PostUI(() => UpdateStatusInUI(
                        $"<color={SVNColors.Success}><b>SUCCESS:</b> svn:global-ignores deleted locally.\n" +
                        $"<color={SVNColors.Warning}>Don't forget to COMMIT this change to propagate it to the team!</color>"));
                    await RefreshIgnoredPanelCoreAsync(token).ConfigureAwait(false);
                    TriggerStatusRefresh();
                }
                else
                {
                    PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error:</color> Failed to delete property. It might not exist or SVN returned an error."));
                }
            }
            catch (OperationCanceledException)
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Delete cancelled / timed out.</color>"));
            }
            catch (Exception ex)
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error deleting property:</color> {EscapeForTMP(ex.Message)}"));
            }
            finally { ExitProcessing(); }
        }

        public void OpenIgnoreConfigInEditor() => OpenIgnoreConfigInEditorAction();

        private async Task ReloadIgnoreRulesAsync()
        {
            if (svnManager == null || string.IsNullOrEmpty(svnManager.WorkingDir))
            {
                SVNLogBridge.LogToOutput($"<color={SVNColors.Warning}>[SVN]</color> Cannot reload: WorkingDir is null or empty.");
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error:</color> Working directory is not set."));
                return;
            }
            LoadIgnoreRulesFromFile(svnManager.WorkingDir);
            InvalidateSvnRulesCache();
            await RefreshIgnoredPanelCoreAsync().ConfigureAwait(false);
            TriggerStatusRefresh();
        }

        public bool IsPathIgnoredLocally(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return false;
            if (!EnsureRulesLoaded())
                return false;

            string normalized = relativePath.Replace("\\", "/").TrimStart('/');
            bool? isDir = normalized.EndsWith("/") ? true : (bool?)null;
            normalized = normalized.TrimEnd('/');

            List<string> rulesCopy;
            lock (_cacheLock)
            {
                if (_cachedIgnoreRules.Count == 0) return false;
                rulesCopy = new List<string>(_cachedIgnoreRules);
            }

            if (!isDir.HasValue)
            {
                try
                {
                    string root = svnManager?.WorkingDir;
                    if (!string.IsNullOrWhiteSpace(root))
                    {
                        string full = Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(full)) isDir = true;
                        else if (File.Exists(full)) isDir = false;
                    }
                }
                catch { }
            }

            return IsIgnoredByRules(Path.GetFileName(normalized), normalized, rulesCopy, isDir);
        }

        public void FilterOutLocallyIgnored(Dictionary<string, SVNStatus.SvnChangeInfo> statusDict)
        {
            if (statusDict == null || statusDict.Count == 0) return;
            if (!EnsureRulesLoaded()) return;

            List<string> rulesSnapshot;
            lock (_cacheLock)
            {
                if (_cachedIgnoreRules.Count == 0) return;
                rulesSnapshot = new List<string>(_cachedIgnoreRules);
            }

            var toRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ignoredDirectories = new List<string>();

            foreach (var kvp in statusDict)
            {
                if (kvp.Value.Status != "?") continue;
                string relative = kvp.Key.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrWhiteSpace(relative)) continue;
                bool isDirectory = kvp.Value.Size == "DIR";
                string name = Path.GetFileName(relative);
                if (!IsIgnoredByRules(name, relative, rulesSnapshot, isDirectory)) continue;
                toRemove.Add(kvp.Key);
                if (isDirectory) ignoredDirectories.Add(relative);
            }

            foreach (var kvp in statusDict)
            {
                if (kvp.Value.Status != "?") continue;
                string path = kvp.Key.Replace('\\', '/').TrimStart('/');
                foreach (string ignoredDirectory in ignoredDirectories)
                {
                    if (path.Equals(ignoredDirectory, StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith(ignoredDirectory + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        toRemove.Add(kvp.Key);
                        break;
                    }
                }
            }

            foreach (string path in toRemove) statusDict.Remove(path);
        }

        public void FilterOutLocallyIgnored(List<string> paths)
        {
            if (paths == null || paths.Count == 0) return;
            if (!EnsureRulesLoaded()) return;

            List<string> rulesSnapshot;
            lock (_cacheLock)
            {
                if (_cachedIgnoreRules.Count == 0) return;
                rulesSnapshot = new List<string>(_cachedIgnoreRules);
            }

            for (int i = paths.Count - 1; i >= 0; i--)
            {
                string path = paths[i];
                if (string.IsNullOrWhiteSpace(path)) continue;
                string normalized = path.Replace("\\", "/").TrimStart('/');
                bool? isDir = normalized.EndsWith("/") ? true : (bool?)null;
                string rel = normalized.TrimEnd('/');
                string name = Path.GetFileName(rel);
                if (IsIgnoredByRules(name, rel, rulesSnapshot, isDir)) paths.RemoveAt(i);
            }
        }

        public async Task<Dictionary<string, (string status, string size)>> GetIgnoredOnlyAsync(string workingDir, CancellationToken token = default)
        {
            workingDir = NormalizePath(workingDir);
            LoadIgnoreRulesFromFile(workingDir);
            var ignoredDict = new Dictionary<string, (string status, string size)>(StringComparer.OrdinalIgnoreCase);

            string output = await SvnRunner.RunAsync("status --no-ignore", workingDir, false, token).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(output))
            {
                foreach (var line in output.Split(NewLineChars, StringSplitOptions.RemoveEmptyEntries))
                {
                    token.ThrowIfCancellationRequested();
                    if (line.Length >= 8 && line[0] == 'I')
                    {
                        string rawPath = line.Substring(8).Trim();
                        string cleanPath = SvnRunner.CleanSvnPath(rawPath).Replace("\\", "/");
                        ignoredDict[cleanPath] = ("I", Directory.Exists(Path.Combine(workingDir, cleanPath)) ? "DIR" : "FILE");
                    }
                }
            }

            List<string> activeRules = await GetIgnoreRulesFromSvnAsync(workingDir, token).ConfigureAwait(false);
            lock (_cacheLock)
            {
                foreach (var rule in _cachedIgnoreRules)
                {
                    if (!activeRules.Contains(rule, StringComparer.OrdinalIgnoreCase))
                        activeRules.Add(rule);
                }
            }

            if (activeRules.Count > 0 && Directory.Exists(workingDir))
            {
                var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
                string[] allEntries = await Task.Run(() => Directory.GetFileSystemEntries(workingDir, "*", enumOptions), token).ConfigureAwait(false);
                string rootPrefix = workingDir.EndsWith("/") ? workingDir : workingDir + "/";
                foreach (var entry in allEntries)
                {
                    token.ThrowIfCancellationRequested();
                    string normalizedEntry = entry.Replace('\\', '/');
                    if (!normalizedEntry.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string relPath = normalizedEntry.Substring(rootPrefix.Length);
                    if (string.IsNullOrEmpty(relPath)) continue;
                    if (relPath.Split('/').Any(seg => seg == ".svn") || ignoredDict.ContainsKey(relPath)) continue;
                    string name = Path.GetFileName(entry);
                    bool isDir = Directory.Exists(entry);
                    if (IsIgnoredByRules(name, relPath, activeRules, isDir))
                        ignoredDict[relPath] = ("I", isDir ? "DIR" : "FILE");
                }
            }
            return ignoredDict;
        }

        public async Task RefreshIgnoredPanelAsync(CancellationToken token = default)
        {
            if (!TryEnterProcessing()) return;
            try { await RefreshIgnoredPanelCoreAsync(token).ConfigureAwait(false); }
            finally { ExitProcessing(); }
        }

        private async Task RefreshIgnoredPanelCoreAsync(CancellationToken token = default)
        {
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
            {
                PostUI(() => UpdateStatusInUI("Error: Working directory not set!"));
                return;
            }
            LoadIgnoreRulesFromFile(root);
            string ignoreFilePath = ResolveIgnoreFilePath(root);
            var sb = new StringBuilder(4096);

            List<string> fileRulesSnapshot;
            lock (_cacheLock) { fileRulesSnapshot = new List<string>(_cachedIgnoreRules); }

            sb.AppendLine($"<color={SVNColors.Success}><b>Rules loaded from file: {fileRulesSnapshot.Count}</b></color>\n");
            sb.AppendLine("<color=#444444><b>System Info:</b></color>");
            sb.AppendLine($"<color={SVNColors.Dim}>Working Dir:</color> <color={SVNColors.StatusDefault}>{EscapeForTMP(root)}</color>");
            sb.AppendLine($"<color={SVNColors.Dim}>Config File:</color> <color={SVNColors.StatusDefault}>{EscapeForTMP(ignoreFilePath)}</color>");
            bool fileExists = File.Exists(ignoreFilePath);
            string fileStatus = fileExists ? $"<color={SVNColors.Success}>FOUND</color>" : $"<color={SVNColors.Warning}>NOT FOUND</color>";
            sb.AppendLine($"<color={SVNColors.Dim}>File Status:</color> {fileStatus}");
            sb.AppendLine("--------------------------------------------------\n");
            if (!fileExists)
            {
                sb.AppendLine($"<color={SVNColors.Warning}><b>[!] ACTION REQUIRED</b></color>");
                sb.AppendLine("Please ensure <b>.svnignore</b> is located in the folder above to load local rules.");
                sb.AppendLine("--------------------------------------------------\n");
            }

            var fileRuleSet = new HashSet<string>(fileRulesSnapshot, StringComparer.OrdinalIgnoreCase);
            List<string> activeRules = await GetIgnoreRulesFromSvnAsync(root, token).ConfigureAwait(false);
            foreach (var fileRule in fileRulesSnapshot)
            {
                if (!activeRules.Contains(fileRule, StringComparer.OrdinalIgnoreCase))
                    activeRules.Add(fileRule);
            }

            sb.AppendLine($"<color={SVNColors.StatusReplaced}><b>Active Ignore Rules:</b></color>");
            if (activeRules.Count == 0)
            {
                sb.AppendLine($" <color={SVNColors.Warning}>No rules loaded. Click 'Load New Rules' to read .svnignore, or add rules via SVN properties.</color>");
            }
            else
            {
                foreach (var rule in activeRules)
                {
                    bool isFromFile = fileRuleSet.Contains(rule);
                    string color = isFromFile ? SVNColors.Header : SVNColors.Success;
                    sb.AppendLine($"<color={color}> {(isFromFile ? "[FILE]" : "[SVN]")} {EscapeForTMP(rule)}</color>");
                }
            }
            sb.AppendLine($"\n<color={SVNColors.Warning}><i>Use 'Open in Editor' to generate and view the full list of ignored files on disk.</i></color>");

            if (fileRulesSnapshot.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"<color={SVNColors.Success}><b>Successfully loaded {fileRulesSnapshot.Count} rules from:</b></color>");
                sb.AppendLine($"<color={SVNColors.Success}><b>{EscapeForTMP(ignoreFilePath)}</b></color>");
                sb.AppendLine($"<color={SVNColors.Warning}><i>These rules are now active for filtering commit list (local only).</i></color>");
            }
            else if (!fileExists)
            {
                sb.AppendLine();
                sb.AppendLine($"<color={SVNColors.Warning}><b>No rules loaded – .svnignore file missing at:</b></color>");
                sb.AppendLine($"<color={SVNColors.Warning}><b>{EscapeForTMP(ignoreFilePath)}</b></color>");
            }

            string trailingInfo = await BuildPushBreadcrumbAsync(root, token).ConfigureAwait(false);
            sb.AppendLine();
            sb.AppendLine(trailingInfo);
            string result = sb.ToString();
            PostUI(() =>
            {
                if (svnUI?.IgnoredText != null)
                    SVNLogBridge.UpdateUIField(svnUI.IgnoredText, result, "IGNORED", append: false);
            });
        }

        private async Task<string> BuildPushBreadcrumbAsync(string root, CancellationToken token)
        {
            try
            {
                string status = await SvnRunner.RunAsync("status", root, false, token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(status)) return "";
                foreach (var rawLine in status.Split(NewLineChars, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = rawLine.TrimEnd('\r');
                    if (line.Length < 9) continue;
                    string statusCols = line.Substring(0, 8);
                    string path = line.Substring(8).Trim();
                    bool propertyChanged = statusCols[1] == 'M' && statusCols[0] == ' ';
                    if (propertyChanged && (path == "." || path.Length == 0))
                    {
                        return $"<color={SVNColors.Warning}><b>[ACTION REQUIRED]</b> Ignore rules pushed but NOT committed.\n" +
                               "Commit the project ROOT folder to share them with the team.</color>";
                    }
                }
            }
            catch { }
            return $"<color={SVNColors.Warning}><i>Tip: edit .svnignore → 'Apply' (push). Rules work locally; commit root after push to share.</i></color>";
        }

        private async Task OpenIgnoredFilesInEditorAsync(CancellationToken token = default)
        {
            if (!TryEnterProcessing())
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Error}>Please wait... Another operation is currently running.</color>"));
                return;
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(TimeSpan.FromSeconds(120));
            CancellationToken linkedToken = cts.Token;
            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root))
                {
                    PostUI(() => UpdateStatusInUI("Error: Working directory not set!"));
                    return;
                }
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}><b>[DISK SCAN]</b> Scanning all local files against ignore rules...\nThis may take 10-30 seconds for large projects. Please wait.</color>"));
                LoadIgnoreRulesFromFile(root);

                List<string> fileRulesSnapshot;
                lock (_cacheLock) { fileRulesSnapshot = new List<string>(_cachedIgnoreRules); }

                List<string> activeRules = await GetIgnoreRulesFromSvnAsync(root, linkedToken).ConfigureAwait(false);
                foreach (var fileRule in fileRulesSnapshot)
                {
                    if (!activeRules.Contains(fileRule, StringComparer.OrdinalIgnoreCase))
                        activeRules.Add(fileRule);
                }

                var fullIgnoredList = new List<string>();
                if (activeRules.Count > 0 && Directory.Exists(root))
                {
                    var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
                    string[] allEntries = await Task.Run(() => Directory.GetFileSystemEntries(root, "*", enumOptions), linkedToken).ConfigureAwait(false);
                    string normalizedRoot = root.Replace('\\', '/').TrimEnd('/');
                    string rootPrefix = normalizedRoot + "/";
                    foreach (var entry in allEntries)
                    {
                        linkedToken.ThrowIfCancellationRequested();
                        string normalizedEntry = entry.Replace('\\', '/');
                        if (!normalizedEntry.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string relPath = normalizedEntry.Substring(rootPrefix.Length);
                        if (string.IsNullOrEmpty(relPath)) continue;
                        if (relPath.Split('/').Any(seg => seg == ".svn")) continue;
                        string name = Path.GetFileName(entry);
                        bool isDir = Directory.Exists(entry);
                        if (IsIgnoredByRules(name, relPath, activeRules, isDir)) fullIgnoredList.Add(relPath);
                    }
                }
                if (fullIgnoredList.Count == 0)
                {
                    PostUI(() => UpdateStatusInUI("No ignored files found to export."));
                    return;
                }
                OpenFullIgnoredListInEditor(fullIgnoredList);
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Success}>Success!</color> Exported {fullIgnoredList.Count} ignored files to text editor."));
            }
            catch (OperationCanceledException)
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Operation canceled or timed out.</color>"));
            }
            catch (Exception ex)
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error opening editor:</color> {EscapeForTMP(ex.Message)}"));
            }
            finally { ExitProcessing(); }
        }

        private void OpenFullIgnoredListInEditor(List<string> ignoredFiles)
        {
            try
            {
                CleanupOldTempFiles();
                string tempFilePath = Path.Combine(Path.GetTempPath(), $"svn_ignored_list_{DateTime.Now:yyyyMMdd_HHmmss}.txt");
                var fileSb = new StringBuilder();
                fileSb.AppendLine("# SVN Ignored Files Report");
                fileSb.AppendLine($"# Root: {svnManager?.WorkingDir}");
                fileSb.AppendLine($"# Generated: {DateTime.Now:G}");
                fileSb.AppendLine($"# Total ignored items: {ignoredFiles.Count}");
                fileSb.AppendLine(new string('-', 60));
                foreach (var path in ignoredFiles) fileSb.AppendLine(path);
                File.WriteAllText(tempFilePath, fileSb.ToString(), new UTF8Encoding(false));
                string editorPath = svnManager?.MergeToolPath;
                try
                {
                    if (!string.IsNullOrWhiteSpace(editorPath) && File.Exists(editorPath))
                    {
                        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = editorPath,
                            Arguments = $"\"{tempFilePath}\"",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                    }
                    else
                    {
                        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = tempFilePath,
                            UseShellExecute = true
                        });
                    }
                }
                catch (Exception ex) { SVNLogBridge.LogErrorToOutput($"[SVN Ignore] Could not open text editor: {EscapeForTMP(ex.Message)}"); }
            }
            catch (Exception ex) { SVNLogBridge.LogErrorToOutput($"[SVN Ignore] Could not create report: {EscapeForTMP(ex.Message)}"); }
        }

        private static void CleanupOldTempFiles()
        {
            try
            {
                string temp = Path.GetTempPath();
                foreach (var file in Directory.GetFiles(temp, "svn_ignored_list_*.txt"))
                {
                    if (File.Exists(file))
                    {
                        var fi = new FileInfo(file);
                        if (fi.CreationTime < DateTime.Now.AddHours(-24))
                        {
                            try { File.Delete(file); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public async Task<List<string>> GetIgnoreRulesFromSvnAsync(string workingDir, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return new List<string>();
            string cacheKey;
            try { cacheKey = Path.GetFullPath(workingDir).Replace('\\', '/').TrimEnd('/'); }
            catch { return new List<string>(); }

            lock (_svnRulesCacheLock)
            {
                if (_svnRulesCache.TryGetValue(cacheKey, out var cached) &&
                    DateTime.UtcNow - cached.time < SvnRulesCacheTtl)
                {
                    return new List<string>(cached.rules);
                }
            }
            var rules = new List<string>();
            try
            {
                string globalOutput = await SvnRunner.RunAsync("propget svn:global-ignores -R --xml .", workingDir, false, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                string localOutput = await SvnRunner.RunAsync("propget svn:ignore -R --xml .", workingDir, false, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                CollectRulesFromPropgetXml(globalOutput, rules);
                CollectRulesFromPropgetXml(localOutput, rules);
                lock (_svnRulesCacheLock)
                {
                    var expired = _svnRulesCache.Where(x => DateTime.UtcNow - x.Value.time >= SvnRulesCacheTtl).Select(x => x.Key).ToList();
                    foreach (string key in expired) _svnRulesCache.Remove(key);
                    _svnRulesCache[cacheKey] = (DateTime.UtcNow, new List<string>(rules));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { SVNLogBridge.LogToOutput($"<color={SVNColors.Warning}>[SVN Ignore]</color> Error fetching rules: {EscapeForTMP(ex.Message)}"); }
            return new List<string>(rules);
        }

        private static void CollectRulesFromPropgetXml(string xml, List<string> rules)
        {
            if (string.IsNullOrWhiteSpace(xml)) return;
            try
            {
                using var sr = new StringReader(xml);
                using var reader = XmlReader.Create(sr, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    IgnoreWhitespace = true
                });
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.Name == "property")
                    {
                        string data = reader.ReadElementContentAsString();
                        if (string.IsNullOrWhiteSpace(data)) continue;
                        foreach (var rawLine in data.Split(NewLineChars, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string trimmed = rawLine.Trim();
                            if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith("#") &&
                                !rules.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                            {
                                rules.Add(trimmed);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) { SVNLogBridge.LogToOutput($"<color={SVNColors.Warning}>[SVN Ignore]</color> XML parse fallback skipped: {EscapeForTMP(ex.Message)}"); }
        }

        private static string TranslateRuleForSvn(string rawRule)
        {
            if (string.IsNullOrWhiteSpace(rawRule)) return null;
            string rule = rawRule.Trim();
            if (rule.StartsWith("#")) return null;
            if (rule.StartsWith("!")) return null;
            if (rule.EndsWith("/")) rule = rule.TrimEnd('/');
            if (string.IsNullOrEmpty(rule)) return null;
            rule = rule.TrimStart('/');
            if (rule.Contains("/"))
            {
                string last = rule.Substring(rule.LastIndexOf('/') + 1);
                if (!string.IsNullOrEmpty(last)) return last;
            }
            return rule;
        }

        private async Task PushLocalRulesToSvnAsync()
        {
            if (!TryEnterProcessing()) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            CancellationToken token = cts.Token;
            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root))
                {
                    PostUI(() => UpdateStatusInUI("Error: Working directory not set!"));
                    return;
                }
                string ignoreFilePath = ResolveIgnoreFilePath(root);
                if (!File.Exists(ignoreFilePath))
                {
                    PostUI(() => UpdateStatusInUI("Error: .svnignore file missing!"));
                    return;
                }
                string rules = await File.ReadAllTextAsync(ignoreFilePath, token).ConfigureAwait(false);
                var allLines = rules.Replace("\r\n", "\n").Split('\n');
                var svnRules = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rawLine in allLines)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string translated = TranslateRuleForSvn(line);
                    if (translated == null) continue;
                    if (seen.Add(translated)) svnRules.Add(translated);
                }
                var oldRules = await GetIgnoreRulesFromSvnAsync(root, token).ConfigureAwait(false);
                string svnRulesText = string.Join("\n", svnRules);
                await SetSvnGlobalIgnorePropertyAsync(root, svnRulesText, token).ConfigureAwait(false);
                InvalidateSvnRulesCache();
                var removed = oldRules.Where(r => !svnRules.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                var added = svnRules.Where(r => !oldRules.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
                var sb = new StringBuilder();
                sb.AppendLine($"<color={SVNColors.Success}><b>SUCCESS:</b> svn:global-ignores replaced on project root.</color>\n");
                if (removed.Count > 0)
                {
                    sb.AppendLine($"<color={SVNColors.Warning}><b>Rules REMOVED for the whole team ({removed.Count}):</b></color>");
                    foreach (var r in removed) sb.AppendLine($" <color={SVNColors.StatusObstructed}>- {EscapeForTMP(r)}</color>");
                    sb.AppendLine();
                }
                if (added.Count > 0)
                {
                    sb.AppendLine($"<color={SVNColors.Header}><b>Rules ADDED ({added.Count}):</b></color>");
                    foreach (var r in added) sb.AppendLine($" <color={SVNColors.Success}>+ {EscapeForTMP(r)}</color>");
                    sb.AppendLine();
                }
                if (removed.Count == 0 && added.Count == 0)
                    sb.AppendLine($"<color={SVNColors.Dim}>No changes — rules identical to the repository.</color>");
                sb.AppendLine($"<color={SVNColors.Warning}><b>NEXT STEP:</b> Commit the project ROOT folder (it now shows 'M' — property change).\n" +
                              "After that, the team runs Update and gets the new rules.</color>");
                PostUI(() => UpdateStatusInUI(sb.ToString()));
                await RefreshIgnoredPanelCoreAsync(token).ConfigureAwait(false);
                TriggerStatusRefresh();
            }
            catch (OperationCanceledException) { PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Push cancelled / timed out.</color>")); }
            catch (Exception ex) { PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error pushing rules:</color> {EscapeForTMP(ex.Message)}")); }
            finally { ExitProcessing(); }
        }

        public static async Task SetSvnGlobalIgnorePropertyAsync(string workingDir, string rulesRawText, CancellationToken token = default)
        {
            string tempFilePath = Path.Combine(Path.GetTempPath(), $"svn_global_ignore_{Guid.NewGuid():N}.txt");
            try
            {
                await File.WriteAllTextAsync(tempFilePath, (rulesRawText ?? string.Empty).Replace("\r\n", "\n"), token).ConfigureAwait(false);
                await SvnRunner.RunAsync($"propset svn:global-ignores -F \"{tempFilePath}\" .", workingDir, false, token).ConfigureAwait(false);
            }
            finally { try { if (File.Exists(tempFilePath)) File.Delete(tempFilePath); } catch { } }
        }

        private static async Task<bool> RunPropDelAsync(string propertyName, string workingDir, CancellationToken token = default)
        {
            try
            {
                await SvnRunner.RunAsync($"propdel {propertyName} .", workingDir, false, token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogToOutput($"<color={SVNColors.Warning}>[SVN Ignore]</color> propdel failed: {EscapeForTMP(ex.Message)}");
                return false;
            }
        }

        private static string ResolveIgnoreFilePath(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return "";
            string root;
            try { root = Path.GetFullPath(workingDir).Replace('\\', '/').TrimEnd('/'); }
            catch { return Path.Combine(workingDir, ".svnignore"); }
            string direct = Path.Combine(root, ".svnignore");
            if (File.Exists(direct)) return direct;
            string inTrunk = Path.Combine(root, "trunk", ".svnignore");
            if (File.Exists(inTrunk)) return inTrunk;
            return direct;
        }

        public void LoadIgnoreRulesFromFile(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return;
            string root;
            try { root = Path.GetFullPath(workingDir).Replace('\\', '/').TrimEnd('/'); }
            catch (Exception ex)
            {
                SVNLogBridge.LogErrorToOutput($"[SVN Ignore] Invalid working directory: {EscapeForTMP(ex.Message)}");
                return;
            }
            string ignoreFilePath = ResolveIgnoreFilePath(root);
            bool missingFile = false;
            bool readError = false;
            int loadedCount = 0;

            lock (_cacheLock)
            {
                _cachedIgnoreRules.Clear();
                _rulesLoadAttempted = true;
                _cachedIgnoreRulesRoot = root;
                if (!File.Exists(ignoreFilePath))
                {
                    missingFile = true;
                }
                else
                {
                    try
                    {
                        foreach (string line in File.ReadLines(ignoreFilePath))
                        {
                            string trimmed = line.Trim();
                            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("#")) continue;
                            if (!_cachedIgnoreRules.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                                _cachedIgnoreRules.Add(trimmed);
                        }
                        loadedCount = _cachedIgnoreRules.Count;
                    }
                    catch (Exception ex)
                    {
                        _cachedIgnoreRules.Clear();
                        readError = true;
                        SVNLogBridge.LogToOutput($"<color={SVNColors.Warning}>[SVN]</color> File read error: {EscapeForTMP(ex.Message)}");
                    }
                }
            }

            if (missingFile)
            {
                SVNLogBridge.LogToOutput($"<color={SVNColors.Warning}>[SVN]</color> .svnignore file not found at: {EscapeForTMP(ignoreFilePath)}");
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Not found:</color> .svnignore file does not exist."));
            }
            else if (readError)
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error:</color> Could not read .svnignore file."));
            }
            else
            {
                SVNLogBridge.LogToOutput($"<color={SVNColors.Header}>[SVN]</color> Loaded {loadedCount} rules from: {EscapeForTMP(ignoreFilePath)}");
            }
        }

        private void OpenIgnoreConfigInEditorAction()
        {
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
            {
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error:</color> Working directory not set!"));
                return;
            }
            string filePath = ResolveIgnoreFilePath(root);
            if (!File.Exists(filePath))
            {
                try
                {
                    File.Create(filePath).Dispose();
                    SVNLogBridge.LogToOutput($"<color={SVNColors.Header}>[SVN]</color> Created new .svnignore file.");
                }
                catch (Exception ex)
                {
                    PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}>Error:</color> Could not create .svnignore file: {EscapeForTMP(ex.Message)}"));
                    return;
                }
            }
            try
            {
                string editorPath = svnManager?.MergeToolPath;
                if (!string.IsNullOrWhiteSpace(editorPath) && File.Exists(editorPath))
                {
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = editorPath,
                        Arguments = $"\"{filePath}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                else
                {
                    using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = filePath,
                        UseShellExecute = true
                    });
                }
            }
            catch (Exception ex) { SVNLogBridge.LogErrorToOutput($"[SVN Ignore] Could not open text editor: {EscapeForTMP(ex.Message)}"); }
        }

        private bool ConfirmAction(float currentTime, ref float lastClickTime, string warningMessage)
        {
            const float ConfirmationWindow = 5f;
            const float MinDoubleClickDelay = 0.30f;
            float elapsed = currentTime - lastClickTime;
            if (elapsed > ConfirmationWindow || lastClickTime < 0f)
            {
                lastClickTime = currentTime;
                PostUI(() => UpdateStatusInUI(warningMessage));
                return false;
            }
            if (elapsed < MinDoubleClickDelay)
            {
                lastClickTime = currentTime;
                PostUI(() => UpdateStatusInUI($"<color={SVNColors.Warning}><b>[Ignore]</b></color> Confirmation too fast — press once again."));
                return false;
            }
            lastClickTime = -10f;
            return true;
        }

        private static bool IsIgnoredByRules(string name, string relPath, List<string> rules)
            => IsIgnoredByRules(name, relPath, rules, isDirectory: null);

        private static bool IsIgnoredByRules(string name, string relPath, List<string> rules, bool? isDirectory)
        {
            if (string.IsNullOrEmpty(relPath) || rules == null || rules.Count == 0)
                return false;

            relPath = relPath.Replace("\\", "/").Trim('/');
            if (string.IsNullOrEmpty(relPath)) return false;
            name = Path.GetFileName(relPath);

            bool finalDecision = false;

            foreach (var rawRule in rules)
            {
                if (string.IsNullOrWhiteSpace(rawRule)) continue;
                string rule = rawRule.Trim();
                if (rule.StartsWith("#")) continue;

                bool isNegation = rule.StartsWith("!");
                if (isNegation) rule = rule.Substring(1).Trim();
                if (string.IsNullOrEmpty(rule)) continue;

                bool isDirectoryOnly = rule.EndsWith("/");
                if (isDirectoryOnly) rule = rule.TrimEnd('/');

                bool mustBeRoot = rule.StartsWith("/");
                if (mustBeRoot) rule = rule.TrimStart('/');

                if (string.IsNullOrEmpty(rule)) continue;

                bool matches = MatchesRule(rule, relPath, name, mustBeRoot);

                if (matches && isDirectoryOnly && isDirectory == false)
                {
                    bool ancestorMatches = false;
                    int idx = relPath.Length;
                    while ((idx = relPath.LastIndexOf('/', idx - 1)) > 0)
                    {
                        string parent = relPath.Substring(0, idx);
                        if (MatchesRule(rule, parent, Path.GetFileName(parent), mustBeRoot))
                        {
                            ancestorMatches = true;
                            break;
                        }
                    }
                    if (!ancestorMatches) matches = false;
                }

                if (matches)
                    finalDecision = !isNegation;
            }

            return finalDecision;
        }

        private static bool MatchesRule(string rule, string relPath, string name, bool mustBeRoot)
        {
            if (string.IsNullOrWhiteSpace(rule) || string.IsNullOrWhiteSpace(relPath)) return false;

            rule = rule.Replace('\\', '/').Trim('/');
            relPath = relPath.Replace('\\', '/').Trim('/');

            bool hasSlash = rule.Contains("/");
            bool hasWildcard = rule.Contains("*") || rule.Contains("?");

            if (mustBeRoot)
            {
                if (!hasWildcard)
                {
                    return relPath.Equals(rule, StringComparison.OrdinalIgnoreCase) ||
                           relPath.StartsWith(rule + "/", StringComparison.OrdinalIgnoreCase);
                }
                if (IsMatch(relPath, rule)) return true;
                if (rule.EndsWith("/**", StringComparison.Ordinal))
                {
                    string head = rule.Substring(0, rule.Length - 3);
                    if (!string.IsNullOrEmpty(head) &&
                        (relPath.Equals(head, StringComparison.OrdinalIgnoreCase) ||
                         relPath.StartsWith(head + "/", StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
                return false;
            }

            if (!hasSlash && !hasWildcard)
            {
                foreach (string segment in relPath.Split('/'))
                {
                    if (segment.Equals(rule, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }

            if (!hasSlash && hasWildcard)
            {
                if (IsMatch(name, rule)) return true;
                foreach (string segment in relPath.Split('/'))
                {
                    if (IsMatch(segment, rule)) return true;
                }
                return false;
            }

            if (!hasWildcard)
            {
                return relPath.Equals(rule, StringComparison.OrdinalIgnoreCase) ||
                       relPath.StartsWith(rule + "/", StringComparison.OrdinalIgnoreCase) ||
                       relPath.EndsWith("/" + rule, StringComparison.OrdinalIgnoreCase) ||
                       relPath.Contains("/" + rule + "/", StringComparison.OrdinalIgnoreCase);
            }

            if (IsMatch(relPath, rule)) return true;

            int slashIdx = relPath.IndexOf('/');
            while (slashIdx >= 0)
            {
                string suffix = relPath.Substring(slashIdx + 1);
                if (IsMatch(suffix, rule)) return true;
                slashIdx = relPath.IndexOf('/', slashIdx + 1);
            }

            if (rule.EndsWith("/**", StringComparison.Ordinal))
            {
                string head = rule.Substring(0, rule.Length - 3);
                if (!string.IsNullOrEmpty(head) &&
                    (relPath.Equals(head, StringComparison.OrdinalIgnoreCase) ||
                     relPath.StartsWith(head + "/", StringComparison.OrdinalIgnoreCase) ||
                     relPath.EndsWith("/" + head, StringComparison.OrdinalIgnoreCase) ||
                     relPath.Contains("/" + head + "/", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            int index = relPath.Length;
            while ((index = relPath.LastIndexOf('/', index - 1)) > 0)
            {
                string prefix = relPath.Substring(0, index);
                if (IsMatch(prefix, rule)) return true;
            }

            return false;
        }

        private static bool IsMatch(string text, string pattern)
        {
            if (string.IsNullOrEmpty(pattern)) return false;
            Regex regex;
            lock (_regexCacheLock)
            {
                if (!_regexCache.TryGetValue(pattern, out regex))
                {
                    while (_regexCache.Count >= MaxRegexCacheEntries && _regexCacheOrder.First != null)
                    {
                        string oldestKey = _regexCacheOrder.First.Value;
                        _regexCacheOrder.RemoveFirst();
                        _regexCache.Remove(oldestKey);
                    }

                    var sb = new StringBuilder();
                    sb.Append("^");
                    for (int i = 0; i < pattern.Length; i++)
                    {
                        if (i + 2 < pattern.Length && pattern[i] == '*' && pattern[i + 1] == '*' && pattern[i + 2] == '/')
                        {
                            sb.Append("(.*/)?");
                            i += 2;
                            continue;
                        }
                        if (i + 3 < pattern.Length && pattern[i] == '/' && pattern[i + 1] == '*' && pattern[i + 2] == '*' && pattern[i + 3] == '/')
                        {
                            sb.Append("/(.*/)?");
                            i += 3;
                            continue;
                        }
                        if (i + 2 == pattern.Length && pattern[i] == '/' && pattern[i + 1] == '*' && pattern[i + 2] == '*')
                        {
                            sb.Append("(/.*)?");
                            i += 2;
                            continue;
                        }
                        if (i + 1 < pattern.Length && pattern[i] == '*' && pattern[i + 1] == '*')
                        {
                            sb.Append(".*");
                            i += 1;
                            continue;
                        }
                        if (pattern[i] == '*') { sb.Append("[^/]*"); continue; }
                        if (pattern[i] == '?') { sb.Append("[^/]"); continue; }
                        sb.Append(Regex.Escape(pattern[i].ToString()));
                    }
                    sb.Append("$");
                    regex = new Regex(
                        sb.ToString(),
                        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
                    _regexCache[pattern] = regex;
                    _regexCacheOrder.AddLast(pattern);
                }
            }
            return regex.IsMatch(text);
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private void UpdateStatusInUI(string message)
        {
            if (svnUI?.IgnoredText != null)
            {
                SVNLogBridge.UpdateUIField(svnUI.IgnoredText, $"<color={SVNColors.Warning}>{message}</color>\n", "IGNORED", append: true);
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            return path.Replace("\\", "/").TrimEnd('/');
        }
    }
}
