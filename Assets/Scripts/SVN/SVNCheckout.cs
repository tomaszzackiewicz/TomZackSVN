using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace SVN.Core
{
    public sealed class SVNCheckout : SVNBase, IDisposable
    {
        private CancellationTokenSource _checkoutCTS;
        private readonly CancellationTokenSource _lifetimeCTS = new();
        private long _cachedTotalSizeBytes;
        private bool _canResume;

        private enum OperationState { Idle, Running, Pausing, Paused, Cancelling, Cancelled, Completed, Failed }
        private OperationState _state = OperationState.Idle;
        private readonly object _stateLock = new object();

        private const double BytesInMB = 1024d * 1024d;
        private const double SvnOverheadMultiplier = 2.0d;
        private const int RemoteSizeProbeTimeoutSeconds = 60;

        private DateTime _lastStartAttempt = DateTime.MinValue;
        private const double DebounceIntervalMs = 1000d;
        private string _resolvedKeyPath;
        private int _disposed;

        private SvnUpdateProgressUI _progress;

        private Dictionary<string, long> _cachedFileSizesMap;
        private string _cachedFileSizesUrl;
        private DateTime _cachedFileSizesTime = DateTime.MinValue;
        private static readonly TimeSpan RepoSizeCacheTtl = TimeSpan.FromMinutes(5);
        private readonly object _repoSizeLock = new object();

        public SVNCheckout(SVNUI svnUI, SVNManager manager) : base(svnUI, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        private bool IsInactive() => Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown;

        private static string QuoteSvnArg(string value) =>
            $"\"{SVNShared.EscapeSvnArg(value ?? string.Empty)}\"";

        private static XDocument ParseXmlSafe(string xml)
        {
            int start = xml.IndexOf('<');
            int end = xml.LastIndexOf('>');
            if (start < 0 || end <= start)
                throw new InvalidDataException("XML payload does not contain a valid root element.");

            string sliced = xml.Substring(start, end - start + 1);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            using var sr = new StringReader(sliced);
            using var reader = XmlReader.Create(sr, settings);
            return XDocument.Load(reader, LoadOptions.None);
        }

        private long ReadCachedTotalSizeBytes() => Interlocked.Read(ref _cachedTotalSizeBytes);

        private void WriteCachedTotalSizeBytes(long value) => Interlocked.Exchange(ref _cachedTotalSizeBytes, value);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            try { _lifetimeCTS.Cancel(); }
            catch (ObjectDisposedException) { }

            try
            {
                CancellationTokenSource cts = Volatile.Read(ref _checkoutCTS);
                cts?.Cancel();
            }
            catch (ObjectDisposedException) { }

            _lifetimeCTS.Dispose();
        }

        private string ResolveAndCacheKeyPath()
        {
            string keyPath = ResolveAndValidateKeyPath();
            Volatile.Write(ref _resolvedKeyPath, keyPath);
            return keyPath;
        }

        private string GetCachedKeyPath() => Volatile.Read(ref _resolvedKeyPath);

        private static string FormatSshConfig(string config) =>
            string.IsNullOrWhiteSpace(config) ? string.Empty : " " + config.TrimStart();

        public async void UpdateProjectInfo()
        {
            if (IsInactive()) return;
            try { await UpdateProjectInfoAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (IsInactive()) return;
                SVNLogBridge.LogError($"UpdateProjectInfo failed: {ex}");
                PostToMainThread(() =>
                    SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, $"<color=#FFAA00>Error: {ex.Message}</color>", "Info"));
            }
        }

        private async Task UpdateProjectInfoAsync()
        {
            if (IsInactive() || svnUI?.CheckoutRepoUrlInput == null || svnUI?.CheckoutDestFolderInput == null)
                return;

            string url = svnUI.CheckoutRepoUrlInput.text?.Trim() ?? string.Empty;
            string destPath = svnUI.CheckoutDestFolderInput.text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(url)) return;
            if (string.IsNullOrWhiteSpace(destPath))
            {
                PostToMainThread(() =>
                    SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText,
                        "<color=yellow><b>Info:</b> Enter destination path to check disk space.</color>", "Info"));
                return;
            }

            PostToMainThread(() =>
                SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, "Analyzing repository...", "Info"));

            string keyPath = ResolveAndCacheKeyPath();
            string sshConfig = BuildSshConfigOption(keyPath);
            CancellationToken token = _lifetimeCTS.Token;

            // Size of the exact URL entered by the user (Target).
            long targetSizeBytes = await GetRemoteRepositorySizeAsync(url, sshConfig, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (IsInactive()) return;

            // Size of the complete repository (Repo).
            string repoRootUrl = GetRepositoryRootUrl(url);
            bool hasDistinctRoot = !string.IsNullOrWhiteSpace(repoRootUrl) &&
                !string.Equals(repoRootUrl.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

            long repoSizeBytes;
            if (hasDistinctRoot)
            {
                repoSizeBytes = await GetRemoteRepositorySizeAsync(repoRootUrl, sshConfig, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (IsInactive()) return;
            }
            else
            {
                // The entered URL is already the repository root: Target == Repo.
                repoSizeBytes = targetSizeBytes;
            }

            long cacheSizeBytes = repoSizeBytes > 0 ? repoSizeBytes : targetSizeBytes;
            if (cacheSizeBytes > 0)
                WriteCachedTotalSizeBytes(cacheSizeBytes);

            string structure = await GetRepositoryStructureAsync(url, sshConfig, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (IsInactive()) return;

            string driveLabel;
            long freeSpaceBytes = 0;
            long destDiskBytes = 0;

            try
            {
                string fullPath = Path.GetFullPath(destPath);
                driveLabel = Path.GetPathRoot(fullPath) ?? "?";
                var drive = new DriveInfo(driveLabel);
                freeSpaceBytes = drive.AvailableFreeSpace;
                destDiskBytes = GetDirectorySizeFast(fullPath);
            }
            catch
            {
                driveLabel = "?";
                freeSpaceBytes = 0;
                destDiskBytes = 0;
            }

            long sizingBaseBytes = targetSizeBytes > 0 ? targetSizeBytes : repoSizeBytes;
            long estimatedWorkingCopyBytes = CalculateEstimatedWorkingCopySize(sizingBaseBytes);
            long requiredBytes = estimatedWorkingCopyBytes;

            string destDiskStr = destDiskBytes > 0 ? FormatSize(destDiskBytes) : "0 B";
            string targetSizeStr = targetSizeBytes > 0 ? $"~{FormatSize(targetSizeBytes)}" : "n/a";

            string repoSizeStr;
            if (repoSizeBytes <= 0)
                repoSizeStr = "n/a";
            else if (repoSizeBytes == targetSizeBytes)
                repoSizeStr = $"~{FormatSize(repoSizeBytes)} (same)";
            else
                repoSizeStr = $"~{FormatSize(repoSizeBytes)}";

            string requiredStr = FormatSize(requiredBytes);
            string freeSpaceStr = FormatSize(freeSpaceBytes);

            string spaceColor = freeSpaceBytes < requiredBytes && sizingBaseBytes > 0 ? "red" : "green";
            var sb = new StringBuilder(512);

            sb.Append("<b>Local / Target / Repo Size:</b> ")
              .Append(destDiskStr)
              .Append(" / ").Append(targetSizeStr)
              .Append(" / ").Append(repoSizeStr).Append('\n')
              .Append("<b>Estimated Working Copy:</b> ")
              .Append(estimatedWorkingCopyBytes > 0 ? $"~{FormatSize(estimatedWorkingCopyBytes)}" : "n/a").Append('\n')
              .Append("<b>Required Space:</b> ").Append(requiredStr).Append('\n')
              .Append("<b>Available Space (").Append(driveLabel).Append("):</b> <color=")
              .Append(spaceColor).Append(">").Append(freeSpaceStr).Append("</color>\n\n")
              .Append("<b>Repository Structure:</b>\n").Append(structure).Append("\n\n");

            if (sizingBaseBytes > 0 && freeSpaceBytes < requiredBytes)
                sb.Append("<color=#FFAA00><b>ERROR:</b> Not enough disk space. SVN needs approximately ")
                  .Append(requiredStr).Append(".</color>");
            else if (repoSizeBytes == 0 && targetSizeBytes == 0)
                sb.Append("<color=yellow>Could not determine repository size. The repository may be empty or unreachable.</color>");
            else
                sb.Append("<color=green>Ready to checkout.</color>");

            string finalText = sb.ToString();
            PostToMainThread(() => SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, finalText, "Info"));
        }

        private static long CalculateEstimatedWorkingCopySize(long targetBytes)
        {
            if (targetBytes <= 0)
                return 0;

            double estimate = targetBytes * SvnOverheadMultiplier;
            return estimate >= long.MaxValue ? long.MaxValue : (long)Math.Ceiling(estimate);
        }

        private static string GetRepositoryRootUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return string.Empty;

            string trimmed = url.TrimEnd('/');
            string lower = trimmed.ToLowerInvariant();

            // Check the standard SVN layout markers from the most specific form.
            string[] markers =
            {
                "/trunk/",
                "/trunk",
                "/branches/",
                "/branches",
                "/tags/",
                "/tags"
            };

            int cutIndex = -1;

            for (int i = 0; i < markers.Length; i++)
            {
                int idx = lower.LastIndexOf(markers[i], StringComparison.Ordinal);
                if (idx >= 0 && (cutIndex < 0 || idx < cutIndex))
                    cutIndex = idx;
            }

            return cutIndex > 0 ? trimmed.Substring(0, cutIndex) : trimmed;
        }

        private async Task<string> GetRepositoryStructureAsync(string baseUrl, string sshConfig = "", CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(baseUrl) || IsInactive()) return string.Empty;
            baseUrl = baseUrl.TrimEnd('/');

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCTS.Token, token);

            try
            {
                string output = await SvnRunner.RunAsync(
                    $"list {QuoteSvnArg(baseUrl)} --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig),
                    Path.GetTempPath(), false, linkedCts.Token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output))
                    return "<color=yellow>Repository is empty or unreachable.</color>";

                var entries = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().TrimEnd('/'))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();

                var directoryMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string entry in entries)
                    directoryMap.TryAdd(entry, entry);

                var result = new List<string>(3);
                if (directoryMap.TryGetValue("trunk", out string trunk)) result.Add(trunk);
                if (directoryMap.TryGetValue("branches", out string branches))
                {
                    int count = await GetDirectoryCountAsync($"{baseUrl}/{branches}", sshConfig, linkedCts.Token).ConfigureAwait(false);
                    result.Add($"{branches} ({count} branches)");
                }
                if (directoryMap.TryGetValue("tags", out string tags))
                {
                    int count = await GetDirectoryCountAsync($"{baseUrl}/{tags}", sshConfig, linkedCts.Token).ConfigureAwait(false);
                    result.Add($"{tags} ({count} tags)");
                }

                if (result.Count == 0) return "<color=yellow>No standard SVN structure found (flat repository).</color>";
                return string.Join("\n", result);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                SVNLogBridge.LogError($"Error loading repository structure: {ex.Message}");
                return "<color=#FFAA00>Error loading repository structure.</color>";
            }
        }

        private async Task<int> GetDirectoryCountAsync(string targetUrl, string sshConfig = "", CancellationToken token = default)
        {
            if (IsInactive()) return 0;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCTS.Token, token);

            try
            {
                string output = await SvnRunner.RunAsync(
                    $"list {QuoteSvnArg(targetUrl)} --xml --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig),
                    Path.GetTempPath(), false, linkedCts.Token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(output)) return 0;
                XDocument document = ParseXmlSafe(output);
                return document.Descendants("entry")
                    .Count(x => string.Equals((string)x.Attribute("kind"), "dir", StringComparison.OrdinalIgnoreCase));
            }
            catch { return 0; }
        }

        public async void StartCheckout()
        {
            if (IsInactive()) return;
            try { await StartCheckoutAsync().ConfigureAwait(false); }
            catch (Exception ex) { HandleOperationException(ex); }
        }

        private async Task StartCheckoutAsync()
        {
            if (!CanStartOperation()) return;

            ClearPausedState();

            string url = svnUI?.CheckoutRepoUrlInput?.text?.Trim().TrimEnd('/') ?? string.Empty;
            string path = svnUI?.CheckoutDestFolderInput?.text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(path))
            {
                ShowError("Repository URL and destination path cannot be empty.");
                return;
            }

            if (!IsValidSvnUrl(url))
            {
                ShowError("Invalid SVN URL. Expected svn://, svn+ssh://, http:// or https://.");
                return;
            }

            if (!TryValidatePath(path, out string fullPath)) return;

            if (fullPath.Length > 3)
                fullPath = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (Directory.Exists(fullPath) && Directory.GetFileSystemEntries(fullPath).Length > 0)
            {
                if (Directory.Exists(Path.Combine(fullPath, ".svn")))
                    ShowError("Destination already contains an SVN working copy. Use Resume instead.");
                else
                    ShowError("Destination folder is not empty.");
                return;
            }

            string keyPath = ResolveAndCacheKeyPath();
            if (url.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(keyPath))
            {
                ShowError("SSH repository requires a valid private key.");
                return;
            }

            lock (_stateLock)
            {
                _state = OperationState.Idle;
                _canResume = false;
            }

            string sshConfig = BuildSshConfigOption(keyPath);
            SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, "Calculating repository size...", "SVN");

            Dictionary<string, long> sizeMap = await GetRemoteFileSizesAsync(url, sshConfig, _lifetimeCTS.Token).ConfigureAwait(false);
            if (IsInactive()) return;
            WriteCachedTotalSizeBytes(sizeMap.Values.Sum());

            string checkoutArgs = $"checkout {QuoteSvnArg(url)} {QuoteSvnArg(fullPath)} --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig);
            await ExecuteSvnOperationAsync(url, fullPath, checkoutArgs, false, keyPath, "Downloading").ConfigureAwait(false);
        }

        public async void ResumeCheckout()
        {
            if (IsInactive()) return;
            try { await ResumeCheckoutAsync().ConfigureAwait(false); }
            catch (Exception ex) { HandleOperationException(ex); }
        }

        private async Task ResumeCheckoutAsync()
        {
            if (!CanStartOperation()) return;

            string url = svnUI?.CheckoutRepoUrlInput?.text?.Trim().TrimEnd('/') ?? string.Empty;
            string path = svnUI?.CheckoutDestFolderInput?.text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(path))
            {
                ShowError("Destination path cannot be empty.");
                return;
            }

            if (!TryValidatePath(path, out string fullPath)) return;

            bool canResumeNow;
            lock (_stateLock) { canResumeNow = _canResume; }

            if (!canResumeNow)
            {
                if (TryRestorePausedState(fullPath, url))
                {
                    lock (_stateLock) { _canResume = true; }
                    string savedKey = SVNPrefs.GetString("SVN_CheckoutPaused_KeyPath", string.Empty);
                    if (!string.IsNullOrEmpty(savedKey) && File.Exists(savedKey))
                        Volatile.Write(ref _resolvedKeyPath, savedKey);
                }
                else if (IsRegisteredProject(fullPath))
                {
                    lock (_stateLock) { _canResume = true; }
                    SVNLogBridge.LogToOutput(
                        "<color=yellow>[SVN] Brak zapisanej pauzy — wznawiam zarejestrowany (przerwany) checkout. " +
                        "svn update dokończy pobieranie.</color>");
                }
                else
                {
                    ShowError("Cannot resume. No paused state or registered project found for this path.");
                    return;
                }
            }

            if (!Directory.Exists(Path.Combine(fullPath, ".svn")))
            {
                ShowError("No .svn metadata found. Start a new checkout.");
                return;
            }

            string keyPath = ResolveAndCacheKeyPath();
            string sshConfig = BuildSshConfigOption(keyPath);

            lock (_stateLock) { _state = OperationState.Running; }
            SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, "<color=yellow><b>Resuming checkout...</b></color>", "SVN");

            if (ReadCachedTotalSizeBytes() <= 0)
            {
                Dictionary<string, long> sizeMap = await GetRemoteFileSizesAsync(url, sshConfig, _lifetimeCTS.Token).ConfigureAwait(false);
                if (IsInactive()) return;
                WriteCachedTotalSizeBytes(sizeMap.Values.Sum());
            }

            string updateArgs = "update --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig);
            await ExecuteSvnOperationAsync(url, fullPath, updateArgs, true, keyPath, "Resuming").ConfigureAwait(false);
        }

        private static bool IsRegisteredProject(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;

            string norm = fullPath.Replace("\\", "/").TrimEnd('/');
            List<SVNProject> projects = ProjectSettings.LoadProjects();
            return projects.Any(p =>
                !string.IsNullOrEmpty(p.workingDir) &&
                string.Equals(p.workingDir.Replace("\\", "/").TrimEnd('/'), norm,
                    StringComparison.OrdinalIgnoreCase));
        }

        public void PauseCheckout()
        {
            if (IsInactive()) return;

            lock (_stateLock)
            {
                if (!IsProcessing || _state != OperationState.Running) return;
                _canResume = true;
                _state = OperationState.Pausing;
            }

            string path = svnUI?.CheckoutDestFolderInput?.text?.Trim() ?? string.Empty;
            string url = svnUI?.CheckoutRepoUrlInput?.text?.Trim().TrimEnd('/') ?? string.Empty;
            SavePausedState(path, url, GetCachedKeyPath());

            SVNLogBridge.LogToOutput("<color=yellow>[SVN]</color> Pausing checkout...");
            SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, "<color=yellow>Pausing...</color>", "SVN");

            try
            {
                CancellationTokenSource cts = Volatile.Read(ref _checkoutCTS);
                cts?.Cancel();
            }
            catch (ObjectDisposedException) { }

            lock (_stateLock)
            {
                if (_state == OperationState.Completed || _state == OperationState.Idle)
                    ClearPausedState();
            }
        }

        public void CancelCheckout()
        {
            if (IsInactive()) return;

            lock (_stateLock)
            {
                if (!IsProcessing || _state == OperationState.Cancelling) return;
                _canResume = false;
                _state = OperationState.Cancelling;
            }

            ClearPausedState();

            SVNLogBridge.LogToOutput("<color=#FFAA00>[SVN]</color> Cancelling checkout...");
            SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, "<color=#FFAA00>Cancelling...</color>", "SVN");

            try
            {
                CancellationTokenSource cts = Volatile.Read(ref _checkoutCTS);
                cts?.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        private async Task<Dictionary<string, long>> GetRemoteFileSizesAsync(
            string url, string sshConfig = "", CancellationToken token = default)
        {
            var empty = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(url) || IsInactive()) return empty;
            url = url.TrimEnd('/');

            lock (_repoSizeLock)
            {
                if (_cachedFileSizesMap != null &&
                    string.Equals(_cachedFileSizesUrl, url, StringComparison.OrdinalIgnoreCase) &&
                    DateTime.UtcNow - _cachedFileSizesTime < RepoSizeCacheTtl)
                {
                    return _cachedFileSizesMap;
                }
            }

            try
            {
                string args = $"list --xml -R {QuoteSvnArg(url)} --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCTS.Token, token);
                linkedCts.CancelAfter(TimeSpan.FromSeconds(RemoteSizeProbeTimeoutSeconds));

                string output = await SvnRunner.RunAsync(args, Path.GetTempPath(), false, linkedCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(output)) return empty;

                Dictionary<string, long> sizes = ParseSvnListSizes(output, url);

                if (sizes.Count > 0)
                {
                    long total = sizes.Values.Sum();
                    SVNLogBridge.LogToOutput($"[SVN] Repository size: {total / BytesInMB:F2} MB ({sizes.Count} files)");

                    lock (_repoSizeLock)
                    {
                        _cachedFileSizesMap = sizes;
                        _cachedFileSizesUrl = url;
                        _cachedFileSizesTime = DateTime.UtcNow;
                    }
                }

                return sizes;
            }
            catch (OperationCanceledException)
            {
                if (!IsInactive())
                    SVNLogBridge.LogToOutput("<color=yellow>[SVN] Repository size probe timed out or cancelled — skipping size check.</color>");
                return empty;
            }
            catch (Exception ex)
            {
                if (!IsInactive())
                    SVNLogBridge.LogErrorToOutput($"[SVN] Failed to calculate repository size: {ex.Message}");
                return empty;
            }
        }

        private async Task<long> GetRemoteRepositorySizeAsync(string url, string sshConfig = "", CancellationToken token = default)
        {
            Dictionary<string, long> map = await GetRemoteFileSizesAsync(url, sshConfig, token).ConfigureAwait(false);
            return map.Values.Sum();
        }

        private static Dictionary<string, long> ParseSvnListSizes(string xml, string url)
        {
            var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            try
            {
                XDocument doc = ParseXmlSafe(xml);
                foreach (XElement listNode in doc.Descendants("list"))
                {
                    string listPath = ((string)listNode.Attribute("path") ?? string.Empty)
                        .Trim().Replace('\\', '/').TrimEnd('/');

                    int idx = listPath.IndexOf(url, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0) listPath = listPath.Substring(idx + url.Length);
                    listPath = listPath.Trim('/');

                    foreach (XElement entry in listNode.Elements("entry"))
                    {
                        if (!string.Equals((string)entry.Attribute("kind"), "file", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string name = entry.Element("name")?.Value;
                        string sizeText = entry.Element("size")?.Value;
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(sizeText)) continue;
                        if (!long.TryParse(sizeText, out long size)) continue;

                        string rel = string.IsNullOrEmpty(listPath) ? name : listPath + "/" + name;
                        rel = rel.Replace('\\', '/').TrimStart('/');
                        if (rel.Length > 0)
                            sizes[rel] = size;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogErrorToOutput($"[SVN] Size map parse failed: {ex.Message}");
            }

            return sizes;
        }

        private static async Task<List<string>> GetOutOfDatePathsAsync(string path, CancellationToken token)
        {
            var result = new List<string>();
            try
            {
                string output = await SvnRunner.RunAsync("status -u", path, token: token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(output)) return result;

                using var reader = new StringReader(output);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length > 8 && line[8] == '*')
                    {
                        string rest = line.Substring(9).TrimStart();
                        int sp = rest.IndexOf(' ');
                        if (sp > 0 && long.TryParse(rest.Substring(0, sp), out _))
                            rest = rest.Substring(sp + 1).TrimStart();
                        string clean = rest.Replace('\\', '/').Trim();
                        if (clean.Length > 0) result.Add(clean);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return result;
        }

        private async Task ExecuteSvnOperationAsync(string url, string path, string command, bool isResume, string keyPath, string operationType)
        {
            if (IsInactive()) return;

            if (!TryStart())
            {
                SVNLogBridge.LogToOutput("<color=yellow>[SVN]</color> Operation already running.");
                return;
            }

            int addedCount = 0;
            int updatedCount = 0;
            int conflictCount = 0;
            int itemsProcessed = 0;

            DateTime startTime = DateTime.Now;
            bool isExport = operationType == "Exporting";
            CancellationTokenSource cts = null;
            CancellationToken token = default;
            long sizeBeforeSession = 0;
            long estimatedWorkingCopyBytes = 0;
            SVNBar barModule = null;

            Task logFlushTask = null;
            Task monitorTask = null;
            var logBuffer = new ConcurrentQueue<string>();

            try
            {
                cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCTS.Token);

                lock (_stateLock)
                {
                    _state = OperationState.Running;
                    _checkoutCTS = cts;
                }

                token = cts.Token;
                sizeBeforeSession = Directory.Exists(path) ? GetDirectorySizeFast(path) : 0;

                if (!isExport && !Directory.Exists(path))
                    Directory.CreateDirectory(path);

                barModule = svnManager?.GetModule<SVNBar>();
                if (!isExport && barModule != null)
                {
                    string barProjectName = Path.GetFileName(path.TrimEnd('/', '\\'));
                    barModule.BeginCheckout(barProjectName, path);
                }

                PostToMainThread(() =>
                {
                    SVNLogBridge.LogCheckoutConsole($"<b>[{operationType}]</b> Starting...\n");
                    SVNLogBridge.LogCheckoutConsole($"<b>[Target]</b> {url}\n");
                    SVNLogBridge.LogCheckoutConsole($"<b>[Dest]</b> {path}\n\n");
                });

                if (isResume)
                {
                    PostToMainThread(() =>
                    {
                        SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, "<color=yellow>Cleaning working copy...</color>", "SVN");
                        SVNLogBridge.LogCheckoutConsole("<color=yellow>[Cleanup]</color> Cleaning working copy...\n");
                    });

                    string sshConfigCleanup = BuildSshConfigOption(keyPath);
                    using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, cleanupTimeout.Token);

                    try
                    {
                        await SvnRunner.RunAsync(
                            "cleanup --non-interactive --trust-server-cert" + FormatSshConfig(sshConfigCleanup), path, false, linkedCts.Token).ConfigureAwait(false);
                        PostToMainThread(() =>
                            SVNLogBridge.LogCheckoutConsole("<color=green>[Cleanup]</color> Complete.\n"));
                    }
                    catch (OperationCanceledException) when (cleanupTimeout.IsCancellationRequested && !token.IsCancellationRequested)
                    {
                        PostToMainThread(() =>
                            SVNLogBridge.LogCheckoutConsole("<color=#FFAA00>[Cleanup]</color> Timed out (30s), proceeding...\n"));
                    }

                    token.ThrowIfCancellationRequested();
                }

                logFlushTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            await Task.Delay(200, token).ConfigureAwait(false);
                            FlushLogBuffer(logBuffer);
                        }
                    }
                    catch (OperationCanceledException) { FlushLogBuffer(logBuffer); }
                }, token);

                monitorTask = Task.Run(async () =>
                {
                    try
                    {
                        var sb = new StringBuilder(256);
                        while (!token.IsCancellationRequested)
                        {
                            double elapsedSeconds = Math.Max((DateTime.Now - startTime).TotalSeconds, 1);

                            int curAdded = Volatile.Read(ref addedCount);
                            int curUpdated = Volatile.Read(ref updatedCount);
                            int curConflicts = Volatile.Read(ref conflictCount);
                            double speedFiles = curAdded / elapsedSeconds;

                            string stateText;
                            string statusColor;
                            lock (_stateLock)
                            {
                                if (_state != OperationState.Running && _state != OperationState.Pausing)
                                    break;

                                stateText = _state == OperationState.Pausing ? "Pausing" : operationType;
                                statusColor = _state == OperationState.Pausing ? "yellow" : "green";
                            }

                            sb.Clear();
                            sb.Append("<b>Status:</b> <color=").Append(statusColor).Append('>').Append(stateText).Append("</color>\n")
                              .Append("<b>Time Elapsed:</b> ").AppendFormat("{0:F1}s", elapsedSeconds).Append('\n')
                              .Append("<b>Speed:</b> ").AppendFormat("{0:F1}", speedFiles).Append(" files/sec\n")
                              .Append("<b>Items Added:</b> ").Append(curAdded);

                            if (curUpdated > 0)
                                sb.Append(" | <b>Updated:</b> ").Append(curUpdated);
                            if (curConflicts > 0)
                                sb.Append(" | <b><color=#FFAA00>Conflicts: ").Append(curConflicts).Append("</color></b>");

                            string currentText = sb.ToString();
                            PostToMainThread(() =>
                            {
                                lock (_stateLock)
                                {
                                    if (_state != OperationState.Running && _state != OperationState.Pausing) return;
                                }
                                if (svnUI?.CheckoutStatusInfoText != null)
                                    svnUI.CheckoutStatusInfoText.text = currentText;
                            });

                            await Task.Delay(1000, token).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { }
                }, token);

                string workingDirectory = isResume ? path : Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(workingDirectory))
                    workingDirectory = Path.GetTempPath();
                else if (!Directory.Exists(workingDirectory))
                    Directory.CreateDirectory(workingDirectory);

                string sshConfigForSizes = BuildSshConfigOption(keyPath);

                // 1. Size of the exact URL being checked out (Target).
                Dictionary<string, long> sizeMap = await GetRemoteFileSizesAsync(url, sshConfigForSizes, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                long targetTotalBytes = sizeMap.Values.Sum();
                long totalBytes = targetTotalBytes;
                estimatedWorkingCopyBytes = isExport
                    ? 0
                    : CalculateEstimatedWorkingCopySize(targetTotalBytes);

                // 2. Full repository size (Repo), independent of the selected target.
                string repoRootUrl = GetRepositoryRootUrl(url);
                bool hasDistinctRoot = !string.IsNullOrWhiteSpace(repoRootUrl) &&
                    !string.Equals(repoRootUrl.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

                long repoTotalBytes = 0;

                if (hasDistinctRoot)
                {
                    Dictionary<string, long> rootMap = await GetRemoteFileSizesAsync(repoRootUrl, sshConfigForSizes, token)
                        .ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    repoTotalBytes = rootMap.Values.Sum();
                }
                else
                {
                    // The URL is already the repository root: Target == full repository.
                    repoTotalBytes = totalBytes;
                }

                if (repoTotalBytes <= 0)
                    repoTotalBytes = totalBytes;

                int fallbackTotal = 0;
                if (isResume)
                {
                    List<string> outOfDate = await GetOutOfDatePathsAsync(path, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    fallbackTotal = outOfDate.Count;

                    if (sizeMap.Count > 0 && outOfDate.Count > 0)
                    {
                        var incomingOnly = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                        foreach (string p in outOfDate)
                        {
                            if (sizeMap.TryGetValue(p, out long s))
                                incomingOnly[p] = s;
                        }

                        sizeMap = incomingOnly;
                        totalBytes = sizeMap.Values.Sum();
                    }
                }

                int itemTotal = sizeMap.Count > 0 ? sizeMap.Count : fallbackTotal;
                Dictionary<string, long> weights = sizeMap;

                _progress = new SvnUpdateProgressUI(svnUI?.CheckoutedFilesText);
                _progress.SetTotal(itemTotal, totalBytes, sizeMap, repoTotalBytes, estimatedWorkingCopyBytes);

                PostToMainThread(() =>
                    SVNLogBridge.LogCheckoutConsole("<color=blue><b>[Download]</b> In progress...\n</color>"));

                int sawError = 0;

                string result = await SvnRunner.RunLiveAsync(command, workingDirectory, line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;

                    if (line.Contains("svn: E", StringComparison.Ordinal))
                        Interlocked.Exchange(ref sawError, 1);

                    string cleanLine = line.Replace("\r", "").Replace("\\", "/").Trim();
                    if (string.IsNullOrWhiteSpace(cleanLine)) return;
                    if (cleanLine.All(c => c == '@' || c == '*')) return;
                    if (cleanLine.StartsWith("*****") || cleanLine.StartsWith("@@@@@")) return;

                    cleanLine = cleanLine.Replace("[SVN ERROR]", "").Trim();

                    if (cleanLine.Length >= 2 &&
                        "UAGDCR".Contains(cleanLine[0]) &&
                        cleanLine[1] == ' ')
                    {
                        char status = cleanLine[0];

                        int i = 1;
                        while (i < cleanLine.Length && cleanLine[i] == ' ') i++;
                        string rawPath = i < cleanLine.Length ? cleanLine.Substring(i).Trim() : string.Empty;

                        switch (status)
                        {
                            case 'A': Interlocked.Increment(ref addedCount); break;
                            case 'U':
                            case 'G':
                            case 'R':
                            case 'D': Interlocked.Increment(ref updatedCount); break;
                            case 'C': Interlocked.Increment(ref conflictCount); break;
                        }

                        string itemPath = StripCheckoutItemPath(rawPath, isResume ? string.Empty : path);

                        bool fileKnown = weights.Count > 0 &&
                                         !string.IsNullOrEmpty(itemPath) &&
                                         weights.ContainsKey(itemPath);

                        int currentProcessed = (weights.Count == 0 || fileKnown)
                            ? Interlocked.Increment(ref itemsProcessed)
                            : Volatile.Read(ref itemsProcessed);

                        string prefix = status switch
                        {
                            'U' => "= Updated",
                            'A' => "+ Added",
                            'D' => "- Deleted",
                            'C' => "x Conflict",
                            'G' => "~ Merged",
                            'R' => "~ Replaced",
                            _ => $"  {status}"
                        };
                        string displayLine = $"{prefix}: {itemPath}";

                        string progressStr = string.Empty;
                        if (itemTotal > 0)
                        {
                            progressStr = currentProcessed > itemTotal
                                ? $" ({itemTotal}/{itemTotal}, +{currentProcessed - itemTotal} extra)"
                                : $" ({currentProcessed}/{itemTotal})";
                        }

                        _progress?.OnItem(itemPath, displayLine, progressStr, status == 'C');
                    }
                    else
                    {
                        logBuffer.Enqueue(cleanLine);
                    }
                }, token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();

                bool hasWorkingCopy = Directory.Exists(Path.Combine(path, ".svn"));
                bool hasError = Interlocked.CompareExchange(ref sawError, 0, 0) == 1 ||
                                (!string.IsNullOrWhiteSpace(result) &&
                                 result.Contains("svn: E", StringComparison.OrdinalIgnoreCase));

                if (isExport)
                {
                    if (hasError)
                    {
                        _progress?.Clear();
                        lock (_stateLock) { _state = OperationState.Failed; }
                        PostToMainThread(() => SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText,
                            "<color=#FFAA00><b>Export Failed</b></color>\nCheck console for details.", "SVN"));
                        return;
                    }
                }
                else if (!hasWorkingCopy || hasError)
                {
                    _progress?.Clear();
                    lock (_stateLock) { _state = OperationState.Failed; }

                    if (hasWorkingCopy)
                        barModule?.MarkCheckoutIncomplete(svnManager?.CurrentSnapshot, true);
                    else
                        barModule?.EndUpdateFailed(svnManager?.CurrentSnapshot);

                    PostToMainThread(() => SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText,
                        "<color=#FFAA00><b>Operation Failed</b></color>\nCheck console for details.", "SVN"));
                    return;
                }

                lock (_stateLock) { _state = OperationState.Completed; }
                ClearPausedState();

                _progress?.Finish();

                if (!isExport && barModule != null && svnManager != null)
                {
                    var snap = svnManager.CurrentSnapshot ?? new SVNProjectInfoSnapshot
                    {
                        ProjectName = Path.GetFileName(path.TrimEnd('/', '\\')),
                        IsValid = true
                    };
                    snap.IsValid = true;
                    svnManager.CurrentSnapshot = snap;
                    await barModule.EndCheckout(snap).ConfigureAwait(false);
                }

                TimeSpan elapsed = DateTime.Now - startTime;
                long finalSize = GetDirectorySizeFast(path);
                long downloadedBytes = Math.Max(0, finalSize - sizeBeforeSession);
                double avgSpeedMB = (downloadedBytes / BytesInMB) / Math.Max(elapsed.TotalSeconds, 1);

                int finalAdded = Volatile.Read(ref addedCount);
                int finalUpdated = Volatile.Read(ref updatedCount);
                int finalConflicts = Volatile.Read(ref conflictCount);

                PostToMainThread(() =>
                {
                    var report = new StringBuilder(512);
                    report.AppendLine();
                    report.AppendLine("<color=green><b>=========================================</b></color>");
                    report.AppendLine($"<color=green><b>     {operationType.ToUpper()} COMPLETED</b></color>");
                    report.AppendLine("<color=green><b>=========================================</b></color>");
                    report.AppendLine($"Items added:  <b>{finalAdded}</b>");
                    if (finalUpdated > 0)
                        report.AppendLine($"Updated:      <b>{finalUpdated}</b>");
                    report.AppendLine($"Disk usage:   <b>{FormatSize(finalSize)}</b>");
                    if (!isExport && estimatedWorkingCopyBytes > 0)
                        report.AppendLine($"Estimated working copy: <b>~{FormatSize(estimatedWorkingCopyBytes)}</b>");
                    report.AppendLine($"Downloaded:   <b>{FormatSize(downloadedBytes)}</b>");
                    report.AppendLine($"Duration:     <b>{elapsed.TotalSeconds:F1}s</b>");
                    report.AppendLine($"Avg speed:    <b>{avgSpeedMB:F2} MB/s</b>");
                    if (finalConflicts > 0)
                        report.AppendLine($"<color=#FFAA00><b>Conflicts: {finalConflicts}</b></color>");
                    report.AppendLine("<color=green><b>=========================================</b></color>");

                    SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, report.ToString(), "SVN");
                    SVNLogBridge.LogCheckoutConsole($"<color=green><b>[{operationType}]</b> Finished. {finalAdded} items, {elapsed.TotalSeconds:F1}s</color>\n");

                    if (operationType != "Exporting")
                        SVNManager.Instance?.ProjectSelectionPanel?.RefreshList();
                });

                SVNLogBridge.LogLine($"<color=green><b>[{operationType}]</b> Finished. {finalAdded} items, {elapsed.TotalSeconds:F1}s</color>");

                SVNPollingService pollingService = SVNManager.Instance?.GetComponent<SVNPollingService>();
                pollingService?.ResetRevisionTracking();

                if (!isExport)
                {
                    string displayName = SVNProjectNaming.BuildDisplayName(url, path);
                    if (string.IsNullOrWhiteSpace(displayName))
                        displayName = Path.GetFileName(path.TrimEnd('/', '\\'));

                    string resolvedKey = keyPath ?? GetCachedKeyPath();
                    var activeProject = new SVNProject
                    {
                        projectName = displayName,
                        repoUrl = url,
                        workingDir = path,
                        privateKeyPath = resolvedKey,
                        lastOpened = DateTime.Now
                    };
                    SVNManager.Instance?.SetActiveProject(activeProject);
                    RegisterProjectInList(path, url, resolvedKey);
                }
            }
            catch (OperationCanceledException)
            {
                TimeSpan elapsed = DateTime.Now - startTime;
                int finalAdded = Volatile.Read(ref addedCount);
                long diskSize = GetDirectorySizeFast(path);

                bool isPaused;
                lock (_stateLock)
                {
                    isPaused = _state == OperationState.Pausing;
                    _state = isPaused ? OperationState.Paused : OperationState.Cancelled;
                }

                string resolvedKey = keyPath ?? GetCachedKeyPath();
                bool hasWc = Directory.Exists(Path.Combine(path, ".svn"));

                if (!isExport && hasWc)
                {
                    RegisterProjectInList(path, url, resolvedKey);
                    SVNLogBridge.LogToOutput(
                        $"<color=yellow>[SVN] Interrupted checkout saved as project: <b>{Path.GetFileName(path.TrimEnd('/', '\\'))}</b>. " +
                        "Use Resume in the Checkout panel to finish downloading.</color>");
                }

                if (!isPaused)
                    ClearPausedState();

                if (hasWc)
                    _progress?.FinishIncomplete(isPaused ? "PAUSED" : "CANCELLED");
                else
                    _progress?.Clear();

                if (!isExport)
                {
                    if (hasWc)
                        barModule?.MarkCheckoutIncomplete(svnManager?.CurrentSnapshot, true);
                    else
                        barModule?.EndUpdateFailed(svnManager?.CurrentSnapshot);
                }

                string statusMsg = isPaused ? "PAUSED" : "CANCELLED";

                PostToMainThread(() =>
                {
                    var report = new StringBuilder(256);
                    report.AppendLine();
                    report.AppendLine("<color=#FFAA00><b>=========================================</b></color>");
                    report.AppendLine($"<color=#FFAA00><b>     OPERATION {statusMsg}</b></color>");
                    report.AppendLine("<color=#FFAA00><b>=========================================</b></color>");
                    report.AppendLine($"Items downloaded: <b>{finalAdded}</b>");
                    report.AppendLine($"Duration:         <b>{elapsed.TotalSeconds:F1}s</b>");
                    report.AppendLine($"Disk preserved:   <b>{FormatSize(diskSize)}</b>");
                    report.AppendLine("<color=#FFAA00><b>=========================================</b></color>");

                    SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText, report.ToString(), "SVN");
                    SVNLogBridge.LogCheckoutConsole($"<color=#FFAA00><b>[{operationType}]</b> {statusMsg}. {finalAdded} items, {elapsed.TotalSeconds:F1}s</color>\n");
                });
            }
            catch (Exception ex)
            {
                lock (_stateLock) { _state = OperationState.Failed; }

                bool hasWc = Directory.Exists(Path.Combine(path, ".svn"));

                if (hasWc)
                    _progress?.FinishIncomplete("FAILED");
                else
                    _progress?.Clear();

                if (!isExport)
                {
                    if (hasWc)
                        barModule?.MarkCheckoutIncomplete(svnManager?.CurrentSnapshot, true);
                    else
                        barModule?.EndUpdateFailed(svnManager?.CurrentSnapshot);
                }

                PostToMainThread(() =>
                {
                    SVNLogBridge.LogCheckoutConsole($"\n<color=#FF4444><b>ERROR:</b> {ex.Message}</color>\n\n");
                    SVNLogBridge.UpdateUIField(svnUI?.CheckoutStatusInfoText,
                        $"<color=#FFAA00>Error: {ex.Message}</color>", "SVN");
                });

                SVNLogBridge.LogErrorToOutput($"[SVN] Operation failed:\n{ex}");
            }
            finally
            {
                try { cts?.Cancel(); } catch { }
                try { if (logFlushTask != null) await logFlushTask.ConfigureAwait(false); } catch { }
                try { if (monitorTask != null) await monitorTask.ConfigureAwait(false); } catch { }
                FlushLogBuffer(logBuffer);

                Interlocked.CompareExchange(ref _checkoutCTS, null, cts);
                End();
                cts?.Dispose();

                lock (_stateLock) { if (_state != OperationState.Paused) _state = OperationState.Idle; }
            }
        }

        public async void ExportRepository()
        {
            if (IsInactive()) return;
            try { await ExportRepositoryAsync().ConfigureAwait(false); }
            catch (Exception ex) { HandleOperationException(ex); }
        }

        private async Task ExportRepositoryAsync()
        {
            if (!CanStartOperation()) return;

            if (!TryValidateExportCommon(out string url, out string fullPath, out string keyPath, out string errorMsg))
            {
                if (!string.IsNullOrEmpty(errorMsg)) ShowError(errorMsg);
                return;
            }

            lock (_stateLock) { _canResume = false; }

            string sshConfig = BuildSshConfigOption(keyPath);
            string exportArgs = $"export {QuoteSvnArg(url)} {QuoteSvnArg(fullPath)} --force --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig);
            await ExecuteSvnOperationAsync(url, fullPath, exportArgs, false, keyPath, "Exporting").ConfigureAwait(false);
        }

        public async void ExportRevision(string revision)
        {
            if (IsInactive()) return;
            try { await ExportRevisionAsync(revision).ConfigureAwait(false); }
            catch (Exception ex) { HandleOperationException(ex); }
        }

        public async Task ExportRevisionAsync(string revision)
        {
            if (!CanStartOperation()) return;

            if (!TryValidateExportCommon(out string url, out string fullPath, out string keyPath, out string errorMsg))
            {
                if (!string.IsNullOrEmpty(errorMsg)) ShowError(errorMsg);
                return;
            }

            lock (_stateLock) { _canResume = false; }

            string revArg = string.IsNullOrWhiteSpace(revision) ? string.Empty : $" -r {QuoteSvnArg(revision.Trim())}";
            string sshConfig = BuildSshConfigOption(keyPath);
            string exportArgs = $"export{revArg} {QuoteSvnArg(url)} {QuoteSvnArg(fullPath)} --force --non-interactive --trust-server-cert" + FormatSshConfig(sshConfig);
            await ExecuteSvnOperationAsync(url, fullPath, exportArgs, false, keyPath, "Exporting").ConfigureAwait(false);
        }

        private bool TryValidateExportCommon(out string url, out string fullPath, out string keyPath, out string errorMsg)
        {
            url = null;
            fullPath = null;
            keyPath = null;
            errorMsg = null;

            url = svnUI?.CheckoutRepoUrlInput?.text?.Trim().TrimEnd('/') ?? string.Empty;
            string path = svnUI?.CheckoutDestFolderInput?.text?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(path))
            {
                errorMsg = "Please enter both Repository URL and Destination Folder in the Checkout panel.";
                SVNLogBridge.LogLine("<color=#FFAA00>Export: Both URL and destination folder must be provided.</color>");
                return false;
            }

            if (!IsValidSvnUrl(url))
            {
                errorMsg = "Invalid SVN URL.";
                SVNLogBridge.LogLine("<color=#FFAA00>Export: Invalid SVN URL.</color>");
                return false;
            }

            if (!TryValidatePath(path, out fullPath)) return false;

            if (Directory.Exists(fullPath) && Directory.GetFileSystemEntries(fullPath).Length > 0)
            {
                errorMsg = $"Destination folder is not empty: {fullPath}\nPlease choose an empty or non-existent folder.";
                SVNLogBridge.LogLine($"<color=#FFAA00>{errorMsg}</color>");
                return false;
            }

            keyPath = ResolveAndCacheKeyPath();
            if (url.StartsWith("svn+ssh://", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(keyPath))
            {
                errorMsg = "SSH repository requires a valid private key.";
                SVNLogBridge.LogLine("<color=#FFAA00>Export: SSH key required but not provided.</color>");
                return false;
            }

            return true;
        }

        private bool CanStartOperation()
        {
            if (IsInactive()) return false;

            lock (_stateLock)
            {
                double elapsed = (DateTime.Now - _lastStartAttempt).TotalMilliseconds;
                if (elapsed < DebounceIntervalMs)
                {
                    SVNLogBridge.LogToOutput("<color=yellow>[SVN]</color> Please wait...");
                    return false;
                }
                _lastStartAttempt = DateTime.Now;

                if (IsProcessing)
                {
                    SVNLogBridge.LogToOutput("<color=yellow>[SVN]</color> Another operation is already running.");
                    return false;
                }
                return true;
            }
        }

        private void FlushLogBuffer(ConcurrentQueue<string> logBuffer)
        {
            if (logBuffer == null || logBuffer.IsEmpty || IsInactive()) return;
            var lines = new List<string>();
            while (logBuffer.TryDequeue(out string line))
                lines.Add(line);
            if (lines.Count == 0) return;
            string text = string.Join("\n", lines) + "\n";
            PostToMainThread(() => SVNLogBridge.LogCheckoutConsole(text));
        }

        private static long GetDirectorySizeFast(string folderPath) =>
            Directory.Exists(folderPath) ? CalculateDirectorySizeSafe(new DirectoryInfo(folderPath)) : 0L;

        private static long CalculateDirectorySizeSafe(DirectoryInfo directory)
        {
            long size = 0;
            try
            {
                var options = new EnumerationOptions { IgnoreInaccessible = true };

                foreach (FileInfo file in directory.EnumerateFiles("*", options))
                {
                    try { size += file.Length; }
                    catch { }
                }

                foreach (DirectoryInfo subDir in directory.EnumerateDirectories("*", options))
                    size += CalculateDirectorySizeSafe(subDir);
            }
            catch { }

            return size;
        }

        private static void RegisterProjectInList(string path, string url, string keyPath)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            ProjectSettings.AddOrUpdateProject(path, (p, created) =>
            {
                if (created)
                {
                    string auto = SVNProjectNaming.BuildDisplayName(url, path);
                    if (!string.IsNullOrWhiteSpace(auto))
                        p.projectName = auto;
                }

                p.repoUrl = url;
                p.privateKeyPath = keyPath;
                p.lastOpened = DateTime.Now;
            });

            string normalizedPath = path.Replace("\\", "/").TrimEnd('/');
            SVNPrefs.SetString("SVN_LastOpenedProjectPath", normalizedPath);
        }

        private static void SavePausedState(string path, string url, string keyPath)
        {
            SVNPrefs.SetString("SVN_CheckoutPaused_Path", path ?? string.Empty);
            SVNPrefs.SetString("SVN_CheckoutPaused_Url", url ?? string.Empty);
            SVNPrefs.SetString("SVN_CheckoutPaused_KeyPath", keyPath ?? string.Empty);
        }

        private static void ClearPausedState()
        {
            SVNPrefs.DeleteKey("SVN_CheckoutPaused_Path");
            SVNPrefs.DeleteKey("SVN_CheckoutPaused_Url");
            SVNPrefs.DeleteKey("SVN_CheckoutPaused_KeyPath");
        }

        private static bool TryRestorePausedState(string currentPath, string currentUrl)
        {
            string savedPath = SVNPrefs.GetString("SVN_CheckoutPaused_Path", string.Empty);
            string savedUrl = SVNPrefs.GetString("SVN_CheckoutPaused_Url", string.Empty);

            if (string.IsNullOrEmpty(savedPath) || string.IsNullOrEmpty(savedUrl))
                return false;

            string normSavedPath = savedPath.Replace("\\", "/").TrimEnd('/');
            string normCurrentPath = (currentPath ?? string.Empty).Replace("\\", "/").TrimEnd('/');
            string normSavedUrl = savedUrl.TrimEnd('/');
            string normCurrentUrl = (currentUrl ?? string.Empty).TrimEnd('/');

            return string.Equals(normSavedPath, normCurrentPath, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(normSavedUrl, normCurrentUrl, StringComparison.OrdinalIgnoreCase);
        }

        private static string StripCheckoutItemPath(string rawPath, string destFullPath)
        {
            if (string.IsNullOrEmpty(rawPath)) return rawPath;

            string p = rawPath.Replace('\\', '/').Trim().Trim('"');
            if (p.Length == 0) return p;

            string full = (destFullPath ?? string.Empty).Replace('\\', '/').TrimEnd('/');

            if (full.Length > 0 && p.StartsWith(full + "/", StringComparison.OrdinalIgnoreCase))
                return p.Substring(full.Length + 1);
            if (full.Length > 0 && string.Equals(p, full, StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            string name = Path.GetFileName(full);
            if (!string.IsNullOrEmpty(name) && p.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase))
                return p.Substring(name.Length + 1);

            return p;
        }
    }
}
