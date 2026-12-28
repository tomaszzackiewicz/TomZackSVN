using SFB;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public sealed class SVNExternal : SVNBase, IDisposable
    {
        private readonly SemaphoreSlim _processingLock = new SemaphoreSlim(1, 1);
        private int _disposed;
        private int _lockHeld;
        private int _dialogOpen;
        private volatile bool _lastExportSucceeded;

        public bool LastExportSucceeded => _lastExportSucceeded;
        public bool IsDialogOpen => Volatile.Read(ref _dialogOpen) == 1;

        public SVNExternal(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        private bool IsInactive() => Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown;

        private readonly struct DialogScope : IDisposable
        {
            private readonly SVNExternal _owner;
            private readonly bool _entered;

            public DialogScope(SVNExternal owner)
            {
                _owner = owner;
                _entered = owner != null && Interlocked.Exchange(ref owner._dialogOpen, 1) == 0;
            }

            public void Dispose()
            {
                if (_entered && _owner != null)
                    Interlocked.Exchange(ref _owner._dialogOpen, 0);
            }
        }

        private DialogScope EnterDialogScope() => new DialogScope(this);

        private void LogSafe(string msg)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(msg)) return;
            SVNLogBridge.LogLine(msg);
        }

        private void LogErrorSafe(string msg)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(msg)) return;
            SVNLogBridge.LogError(msg);
        }

        private void LogErrorToOutputSafe(string msg)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(msg)) return;
            SVNLogBridge.LogErrorToOutput(msg);
        }

        private async Task<bool> TryAcquireLockAsync(CancellationToken token = default)
        {
            if (IsInactive()) return false;

            try
            {
                if (!await _processingLock.WaitAsync(0, token).ConfigureAwait(false))
                    return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (IsInactive())
            {
                try { _processingLock.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
                return false;
            }

            Interlocked.Exchange(ref _lockHeld, 1);
            IsProcessing = true;
            return true;
        }

        private void ReleaseLockSafe()
        {
            if (Interlocked.Exchange(ref _lockHeld, 0) == 0)
                return;

            IsProcessing = false;
            try
            {
                _processingLock.Release();
            }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        public void OpenInExplorer()
        {
            if (IsInactive()) return;

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    LogSafe("<color=#FFAA00>Error: Working directory is not set or does not exist!</color>");
                    return;
                }

                OpenFolderInFileManager(root);
                LogSafe($"<color=green>Explorer:</color> Opened {EscapeForTMP(root)}");
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Explorer Error:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        public void OpenInExplorerAndSelect(string relativePath)
        {
            if (IsInactive()) return;

            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrEmpty(root)) return;

                string fullPath = Path.Combine(root, relativePath ?? string.Empty)
                    .Replace('/', Path.DirectorySeparatorChar);

                if (File.Exists(fullPath) || Directory.Exists(fullPath))
                    SelectPathInFileManager(fullPath);
                else
                    OpenFolderInFileManager(root);
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Explorer Error:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        private static void OpenFolderInFileManager(string path)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            string winPath = path.Replace('/', '\\');
            SafeStart(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{winPath}\"",
                UseShellExecute = true
            });
#elif UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
            SafeStart(new ProcessStartInfo("open", $"\"{path}\"") { UseShellExecute = false });
#else
            try
            {
                SafeStart(new ProcessStartInfo("xdg-open", $"\"{path}\"") { UseShellExecute = false });
            }
            catch
            {
                Application.OpenURL("file://" + path);
            }
#endif
        }

        private static void SelectPathInFileManager(string fullPath)
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            string winPath = fullPath.Replace('/', '\\');
            SafeStart(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{winPath}\"",
                UseShellExecute = true
            });
#elif UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
            SafeStart(new ProcessStartInfo("open", $"-R \"{fullPath}\"") { UseShellExecute = false });
#else
            string dir = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) : fullPath;
            OpenFolderInFileManager(dir ?? fullPath);
#endif
        }

        private static void SafeStart(ProcessStartInfo psi)
        {
            using var p = Process.Start(psi);
        }

        public async void ShowChangesForSelected(string relativePath)
        {
            if (IsInactive()) return;

            try
            {
                await ShowChangesForSelectedAsync(relativePath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Diff Critical Error:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        private async Task ShowChangesForSelectedAsync(string relativePath)
        {
            if (IsInactive()) return;

            if (string.IsNullOrEmpty(relativePath))
            {
                LogSafe("<color=yellow>Warning:</color> No file selected for Diff.");
                return;
            }

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                LogSafe("<color=#FFAA00>Error:</color> Working directory is not set.");
                return;
            }

            string fullPath = Path.Combine(root, relativePath);
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                LogSafe("<color=#FFAA00>Error:</color> File not found on disk.");
                return;
            }

            LogSafe($"Opening Diff for: {EscapeForTMP(relativePath)}...");

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            try
            {
                SafeStart(new ProcessStartInfo
                {
                    FileName = "TortoiseProc.exe",
                    Arguments = $"/command:diff /path:\"{fullPath.Replace('/', '\\')}\"",
                    UseShellExecute = true
                });
                return;
            }
            catch
            {
                // TortoiseProc niedostępny — fallback niżej.
            }
#endif

            var diffModule = svnManager?.GetModule<SVNDiff>();
            if (diffModule != null)
            {
                await diffModule.ShowDiff(relativePath).ConfigureAwait(false);
            }
            else
            {
                LogSafe("<color=yellow>Notice:</color> SVNDiff module unavailable — cannot display diff.");
            }
        }

        public void BrowseDestinationFolderPathLoad()
        {
            if (IsInactive()) return;

            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFolderPanel("Select SVN Working Directory", string.Empty, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
            {
                LogSafe("Folder selection canceled.");
                return;
            }

            string p = NormalizePath(paths[0]);

            if (svnUI?.LoadDestFolderInput != null)
                svnUI.LoadDestFolderInput.text = p;

            LogSafe($"SVN path selected: {EscapeForTMP(p)}");
            _ = LoadSelectedPathAsProjectAsync(p);
        }

        private async Task LoadSelectedPathAsProjectAsync(string path)
        {
            if (IsInactive() || svnManager == null) return;

            try
            {
                SVNProject project = ProjectSettings.AddOrUpdateProject(path, (p, created) =>
                {
                    if (created)
                        p.projectName = Path.GetFileName(path.Replace("\\", "/").TrimEnd('/'));
                    p.lastOpened = DateTime.UtcNow;
                });

                bool loaded = await svnManager.LoadProject(project).ConfigureAwait(false);
                if (!loaded)
                    LogSafe($"<color=#FFAA00>[Load]</color> '{EscapeForTMP(path)}' is not a valid SVN working copy — project not loaded.");
            }
            catch (Exception ex)
            {
                LogErrorSafe($"Failed to load project: {ex.Message}");
            }
        }

        public void BrowsePrivateKeyPathLoad()
        {
            if (IsInactive()) return;

            var ext = new[]
            {
                new ExtensionFilter("Private Key Files", "ppk", "key", "pem", "ssh"),
                new ExtensionFilter("All Files", "*")
            };

            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFilePanel("Select Private Key File", string.Empty, ext, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
            {
                LogSafe("Private Key selection canceled.");
                return;
            }

            string p = NormalizePath(paths[0]);

            if (svnManager != null)
                svnManager.CurrentKey = p;
            SvnRunner.KeyPath = p;

            if (svnUI?.LoadPrivateKeyInput != null)
                svnUI.LoadPrivateKeyInput.text = p;

            LogSafe($"Private Key path set to: {EscapeForTMP(p)}");
        }

        public void BrowseDestinationFolderPathAdd()
        {
            if (IsInactive()) return;

            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFolderPanel("Select SVN Working Directory", string.Empty, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0])) return;

            string p = NormalizePath(paths[0]);
            if (svnUI?.AddProjectFolderPathInput != null)
                svnUI.AddProjectFolderPathInput.text = p;

            if (svnUI?.AddProjectNameInput != null &&
                string.IsNullOrEmpty(svnUI.AddProjectNameInput.text))
            {
                svnUI.AddProjectNameInput.text = Path.GetFileName(p);
            }
        }

        public void BrowsePrivateKeyPathAdd()
        {
            if (IsInactive()) return;

            var ext = new[]
            {
                new ExtensionFilter("Private Key Files", "ppk", "key", "pem", "ssh"),
                new ExtensionFilter("All Files", "*")
            };

            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFilePanel("Select Private Key", string.Empty, ext, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0])) return;

            if (svnUI?.AddProjectKeyPathInput != null)
                svnUI.AddProjectKeyPathInput.text = NormalizePath(paths[0]);
        }

        public void BrowseDestinationFolderPathCheckout()
        {
            if (IsInactive()) return;

            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFolderPanel("Select Checkout Destination Directory", string.Empty, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0])) return;

            string p = NormalizePath(paths[0]);
            if (svnUI?.CheckoutDestFolderInput != null)
                svnUI.CheckoutDestFolderInput.text = p;

            LogSafe($"[Checkout] Destination path set to: {EscapeForTMP(p)}");
        }

        public void BrowsePrivateKeyPathCheckout()
        {
            if (IsInactive()) return;

            var ext = new[] { new ExtensionFilter("All Files", "*") };
            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFilePanel("Select SSH Private Key for Checkout", string.Empty, ext, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0])) return;

            string p = NormalizePath(paths[0]);
            if (svnUI?.CheckoutPrivateKeyInput != null)
                svnUI.CheckoutPrivateKeyInput.text = p;

            LogSafe($"[Checkout] SSH Key path set to: {EscapeForTMP(p)}");
        }

        public void BrowseResolveFilePath()
        {
            if (IsInactive()) return;

            BrowseFileRelativeToWorkingDir(
                "Select File to Resolve",
                path =>
                {
                    if (svnUI?.ResolveTargetFileInput != null)
                    {
                        svnUI.ResolveTargetFileInput.text = path;
                        LogSafe($"<color=green>Resolve:</color> Selected target file: {EscapeForTMP(path)}");
                    }
                    else
                    {
                        LogErrorToOutputSafe("[SVN] ResolveTargetFileInput is not assigned in SVNUI!");
                    }
                });
        }

        public void BrowseDiffFilePath()
        {
            if (IsInactive()) return;

            BrowseFileRelativeToWorkingDir(
                "Select File to Diff",
                path =>
                {
                    if (svnUI?.DiffTargetFileInput != null)
                    {
                        svnUI.DiffTargetFileInput.text = path;
                        LogSafe($"<color=green>Diff:</color> Selected file: {EscapeForTMP(path)}");
                    }
                    else
                    {
                        LogErrorSafe("[SVN] DiffTargetFileInput is not assigned in SVNUI!");
                    }
                });
        }

        public void BrowseBlameFilePath()
        {
            if (IsInactive()) return;

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                LogSafe("<color=#FFAA00>Error:</color> Working Directory is not set or does not exist!");
                return;
            }

            BrowseFileRelativeToWorkingDir(
                "Select File for Blame",
                path =>
                {
                    if (svnUI?.BlameTargetFileInput != null)
                    {
                        svnUI.BlameTargetFileInput.text = path;
                        LogSafe($"<color=green>Blame:</color> Target file set to: {EscapeForTMP(path)}");
                    }
                });
        }

        private void BrowseFileRelativeToWorkingDir(string title, Action<string> onSelected)
        {
            string root = svnManager?.WorkingDir ?? string.Empty;
            var ext = new[] { new ExtensionFilter("All Files", "*") };
            string[] paths;
            using (EnterDialogScope())
                paths = StandaloneFileBrowser.OpenFilePanel(title, root, ext, false);

            if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
                return;

            string sel = NormalizePath(paths[0]);
            string normRoot = NormalizePath(root);

            if (!string.IsNullOrEmpty(normRoot))
            {
                if (sel.Equals(normRoot, StringComparison.OrdinalIgnoreCase))
                {
                    sel = string.Empty;
                }
                else if (sel.StartsWith(normRoot + "/", StringComparison.OrdinalIgnoreCase))
                {
                    sel = sel.Substring(normRoot.Length + 1);
                }
                else
                {
                    LogSafe("<color=yellow>Warning:</color> Selected file is outside of the Working Directory!");
                }
            }

            onSelected?.Invoke(sel);
        }

        public void OpenTortoiseLog()
        {
            if (IsInactive()) return;

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrEmpty(root))
            {
                LogSafe("<color=yellow>Warning:</color> Working directory not set.");
                return;
            }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            try
            {
                SafeStart(new ProcessStartInfo
                {
                    FileName = "TortoiseProc.exe",
                    Arguments = $"/command:log /path:\"{root.Replace('/', '\\')}\"",
                    UseShellExecute = true
                });
                LogSafe("<b>[External]</b> Opening TortoiseSVN Log...");
            }
            catch (Exception ex)
            {
                LogErrorToOutputSafe($"<color=#FFAA00>TortoiseSVN Error:</color> {EscapeForTMP(ex.Message)}");
            }
#else
            LogSafe("<color=yellow>TortoiseSVN is only available on Windows.</color>");
#endif
        }

        public void SaveHistoryToFile(string content)
        {
            if (IsInactive()) return;

            if (string.IsNullOrEmpty(content))
            {
                LogSafe("<color=yellow>Warning:</color> No content to export.");
                return;
            }

            string defaultName = $"SVN_History_{DateTime.Now:yyyyMMdd_HHmm}";
            string path;
            using (EnterDialogScope())
                path = StandaloneFileBrowser.SaveFilePanel("Save SVN History Report", string.Empty, defaultName, "txt");

            if (string.IsNullOrEmpty(path)) return;

            try
            {
                File.WriteAllText(path, content, Encoding.UTF8);
                LogSafe($"<color=green>Success:</color> History exported to {EscapeForTMP(path)}");
                SafeStart(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Export Error:</color> {EscapeForTMP(ex.Message)}");
            }
        }

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern void SHChangeNotify(long wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        private const long SHCNE_UPDATEDIR = 0x00001000L;
        private const uint SHCNF_PATHW = 0x0005;
#endif

        public void RefreshWindowsShellIcons(string targetPath)
        {
            if (IsInactive()) return;

#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            try
            {
                string full = Path.Combine(svnManager?.WorkingDir ?? string.Empty, targetPath ?? string.Empty);
                string dir = File.Exists(full) ? Path.GetDirectoryName(full) : full;

                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    IntPtr ptr = Marshal.StringToHGlobalUni(dir);
                    try
                    {
                        SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, ptr, IntPtr.Zero);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(ptr);
                    }
                }
            }
            catch (Exception ex)
            {
                LogBoth($"[Shell Error] Failed to refresh icons: {EscapeForTMP(ex.Message)}");
            }
#else
            LogBoth("[Shell] Icon refresh is only supported on Windows.");
#endif
        }

        public async void TestConnection()
        {
            if (!await TryAcquireLockAsync().ConfigureAwait(false))
            {
                if (!IsInactive())
                    LogSafe("[WARN] Another operation is already running. Please wait for it to finish.");
                return;
            }

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                await RunDiagnosticsAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogSafe("<color=#8B0000>[DIAG] Timed out (3 min).</color>");
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FF9900>[ERROR]</color> Diagnostics crashed: {EscapeForTMP(ex.Message)}");
            }
            finally
            {
                ReleaseLockSafe();
            }
        }

        private async Task RunDiagnosticsAsync(CancellationToken token)
        {
            bool hadErrors = false;
            var report = new StringBuilder();
            const string colOK = "#00E5FF";
            const string colWARN = "#FFCC00";
            const string colERR = "#FF9900";
            const string colSTEP = "#00008B";

            string workingDir = svnManager?.WorkingDir;
            string sessionToken = svnManager?.SessionToken ?? "n/a";

            report.AppendLine($"Session Token: {EscapeForTMP(sessionToken)}");
            report.AppendLine("====================================");
            report.AppendLine(" CONNECTION DIAGNOSTICS");
            report.AppendLine("====================================");
            report.AppendLine();

            string repoUrl = svnManager?.RepositoryUrl;
            if (string.IsNullOrEmpty(repoUrl))
            {
                report.AppendLine($"<color={colERR}>[ERROR]</color> Repository URL not set.");
                ShowReport(report.ToString());
                return;
            }

            string host = "unknown", protocol = "unknown", port = "unknown";
            string repoPath = "unknown", username = "unknown";
            bool validUrl = true;
            int targetPort = 22;

            // 0 – URL
            LogSafe("[DIAG] [0/10] Checking repository URL...");
            report.AppendLine($"<color={colSTEP}>[0/10] CHECKING REPOSITORY URL...</color>");

            try
            {
                var uri = new Uri(repoUrl);
                host = uri.Host;
                protocol = uri.Scheme.ToUpperInvariant();
                repoPath = uri.AbsolutePath.TrimStart('/');
                username = !string.IsNullOrEmpty(uri.UserInfo)
                    ? uri.UserInfo
                    : (svnManager?.CurrentUserName ?? "unknown");

                if (protocol is "SVN+SSH" or "SSH") targetPort = 22;
                else if (protocol == "HTTPS") targetPort = 443;
                else if (protocol == "HTTP") targetPort = 80;
                else if (protocol == "SVN") targetPort = 3690;

                if (!uri.IsDefaultPort) targetPort = uri.Port;
                port = targetPort.ToString();
            }
            catch (Exception ex)
            {
                validUrl = false;
                hadErrors = true;
                report.AppendLine($"<color={colERR}>[ERROR]</color> Invalid URL: {EscapeForTMP(ex.Message)}");
            }

            report.AppendLine($" Repository URL : {EscapeForTMP(repoUrl)}");
            report.AppendLine($" Protocol : {EscapeForTMP(protocol)}");
            report.AppendLine($" Host : {EscapeForTMP(host)}");
            report.AppendLine($" Port : {EscapeForTMP(port)}");
            report.AppendLine($" Repository Path: {EscapeForTMP(repoPath)}");
            report.AppendLine($" Username : {EscapeForTMP(username)}");
            report.AppendLine();

            if (!validUrl)
            {
                report.AppendLine("====================================");
                report.AppendLine(" DIAGNOSTICS ABORTED");
                report.AppendLine("====================================");
                ShowReport(report.ToString());
                return;
            }

            // 1 – SVN client
            LogSafe("[DIAG] [1/10] Checking SVN client...");
            report.AppendLine($"<color={colSTEP}>[1/10] CHECKING SVN CLIENT...</color>");
            try
            {
                string ver = await SvnRunner.RunAsync("--version --quiet", workingDir, token: token).ConfigureAwait(false);
                report.AppendLine($"<color={colOK}>[OK]</color> SVN client version : {EscapeForTMP(ver.Trim())}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                hadErrors = true;
                report.AppendLine($"<color={colERR}>[ERROR]</color> Unable to detect SVN client: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 2 – OpenSSH
            LogSafe("[DIAG] [2/10] Checking OpenSSH...");
            report.AppendLine($"<color={colSTEP}>[2/10] CHECKING OPENSSH CLIENT...</color>");
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ssh",
                    Arguments = "-V",
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var sshProc = Process.Start(psi);
                if (sshProc != null)
                {
                    var stderrTask = sshProc.StandardError.ReadToEndAsync();
                    var stdoutTask = sshProc.StandardOutput.ReadToEndAsync();
                    await Task.WhenAll(stderrTask, stdoutTask).ConfigureAwait(false);
                    sshProc.WaitForExit(5000);
                    report.AppendLine($"<color={colOK}>[OK]</color> OpenSSH version : {EscapeForTMP(stderrTask.Result.Trim())}");
                }
            }
            catch (Exception ex)
            {
                report.AppendLine($"<color={colWARN}>[WARN]</color> Could not detect OpenSSH version: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 3 – SSH key
            LogSafe("[DIAG] [3/10] Checking SSH key...");
            report.AppendLine($"<color={colSTEP}>[3/10] CHECKING SSH KEY...</color>");
            string keyPath = SvnRunner.KeyPath;
            if (!string.IsNullOrEmpty(keyPath))
            {
                string clean = keyPath.Replace("\"", string.Empty).Trim().Replace("\\", "/");
                if (File.Exists(clean))
                {
                    report.AppendLine($"<color={colOK}>[OK]</color> Key file exists : {EscapeForTMP(clean)}");
                    try
                    {
                        var fi = new FileInfo(clean);
                        report.AppendLine($"<color={colOK}>[OK]</color> Key file size : {fi.Length} bytes");
                        report.AppendLine($"<color={colOK}>[OK]</color> Key file modified : {fi.LastWriteTime}");
                    }
                    catch { }
                }
                else
                {
                    hadErrors = true;
                    report.AppendLine($"<color={colERR}>[ERROR]</color> Key file not found at path: {EscapeForTMP(clean)}");
                }
            }
            else
            {
                report.AppendLine($"<color={colWARN}>[WARN]</color> No SSH key configured.");
            }
            report.AppendLine();

            // 4 – DNS
            LogSafe("[DIAG] [4/10] Testing DNS resolution...");
            report.AppendLine($"<color={colSTEP}>[4/10] TESTING DNS RESOLUTION...</color>");
            try
            {
                var addrs = await System.Net.Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                foreach (var a in addrs)
                    report.AppendLine($"<color={colOK}>[OK]</color> DNS resolved → {EscapeForTMP(a.ToString())}");
            }
            catch (Exception ex)
            {
                hadErrors = true;
                report.AppendLine($"<color={colERR}>[ERROR]</color> DNS resolution failed: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 5 – Ping
            LogSafe("[DIAG] [5/10] Pinging host...");
            report.AppendLine($"<color={colSTEP}>[5/10] TESTING HOST REACHABILITY (ICMP)...</color>");
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                var reply = await ping.SendPingAsync(host, 3000).ConfigureAwait(false);
                if (reply.Status == System.Net.NetworkInformation.IPStatus.Success)
                {
                    report.AppendLine(
                        $"<color={colOK}>[OK]</color> Host reachable : {reply.Address} (response time: {reply.RoundtripTime}ms)");
                }
                else
                {
                    report.AppendLine("<color=black>[INFO]</color> Ping blocked – ICMP may be disabled on this host.");
                }
            }
            catch (Exception ex)
            {
                report.AppendLine($"<color=black>[INFO]</color> Ping unavailable: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 6 – TCP
            LogSafe("[DIAG] [6/10] Testing TCP port...");
            report.AppendLine($"<color={colSTEP}>[6/10] TESTING TCP PORT {targetPort}...</color>");
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                var connectTask = client.ConnectAsync(host, targetPort);

                var completed = await Task.WhenAny(connectTask, Task.Delay(5000, token)).ConfigureAwait(false);

                if (completed == connectTask && client.Connected)
                {
                    report.AppendLine($"<color={colOK}>[OK]</color> TCP port {targetPort} is open and reachable.");
                }
                else
                {
                    _ = connectTask.ContinueWith(t => { try { t.Wait(); } catch { } }, TaskScheduler.Default);
                    client.Close();
                    hadErrors = true;
                    report.AppendLine(
                        $"<color={colERR}>[ERROR]</color> TCP port {targetPort} timed out – service may be down or firewalled.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                hadErrors = true;
                report.AppendLine($"<color={colERR}>[ERROR]</color> TCP test failed: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 7 – SSH
            LogSafe("[DIAG] [7/10] Testing SSH connection...");
            report.AppendLine($"<color={colSTEP}>[7/10] TESTING DIRECT SSH CONNECTION...</color>");
            if (!string.IsNullOrEmpty(keyPath))
            {
                try
                {
                    string cleanKey = keyPath.Replace("\"", string.Empty).Trim().Replace("\\", "/");
                    if (File.Exists(cleanKey))
                    {
                        string sshArgs =
                            $"-T -i \"{cleanKey}\" -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o ConnectTimeout=10 {username}@{host}";

                        var psi = new ProcessStartInfo
                        {
                            FileName = "ssh",
                            Arguments = sshArgs,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };

                        using var sshProc = Process.Start(psi);
                        if (sshProc != null)
                        {
                            var stderrTask = sshProc.StandardError.ReadToEndAsync();
                            var stdoutTask = sshProc.StandardOutput.ReadToEndAsync();

                            bool exited = false;
                            try
                            {
                                exited = await Task.Run(() => sshProc.WaitForExit(10000), token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                try { if (!sshProc.HasExited) sshProc.Kill(); } catch { }
                                _ = stderrTask.ContinueWith(_ => { }, TaskScheduler.Default);
                                _ = stdoutTask.ContinueWith(_ => { }, TaskScheduler.Default);
                                throw;
                            }

                            if (!exited)
                            {
                                try { if (!sshProc.HasExited) sshProc.Kill(); } catch { }
                                _ = stderrTask.ContinueWith(_ => { }, TaskScheduler.Default);
                                _ = stdoutTask.ContinueWith(_ => { }, TaskScheduler.Default);
                                report.AppendLine($"<color={colWARN}>[WARN]</color> SSH handshake timed out after 10 seconds.");
                            }
                            else
                            {
                                string error = (await stderrTask.ConfigureAwait(false)).Trim();
                                if (sshProc.ExitCode == 0)
                                {
                                    report.AppendLine($"<color={colOK}>[OK]</color> SSH connection successfully established.");
                                }
                                else if (sshProc.ExitCode == 1)
                                {
                                    if (error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase) ||
                                        error.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase))
                                    {
                                        hadErrors = true;
                                        report.AppendLine($"<color={colERR}>[ERROR]</color> SSH connection failed: {EscapeForTMP(error)}");
                                    }
                                    else
                                    {
                                        report.AppendLine($"<color={colOK}>[OK]</color> SSH connection established (warnings ignored).");
                                    }
                                }
                                else
                                {
                                    hadErrors = true;
                                    report.AppendLine(
                                        $"<color={colERR}>[ERROR]</color> SSH connection failed with exit code {sshProc.ExitCode} - {EscapeForTMP(error)}");
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    hadErrors = true;
                    report.AppendLine($"<color={colERR}>[ERROR]</color> SSH test failed: {EscapeForTMP(ex.Message)}");
                }
            }
            report.AppendLine();

            // 8 – SVN auth + remote access
            LogSafe("[DIAG] [8/10] Authenticating to repository...");
            report.AppendLine($"<color={colSTEP}>[8/10] TESTING SVN AUTHENTICATION & REMOTE ACCESS...</color>");
            var sw = Stopwatch.StartNew();
            try
            {
                string remoteInfo = await SvnRunner.RunAsync(
                    $"info \"{EscapeSvnArg(repoUrl)}\"",
                    workingDir, token: token).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(remoteInfo))
                    report.AppendLine($"<color={colOK}>[OK]</color> Remote repository accessible via SVN.");

                string uuid = await SvnRunner.RunAsync("info --show-item repos-uuid", workingDir, token: token).ConfigureAwait(false);
                sw.Stop();
                report.AppendLine($"<color={colOK}>[OK]</color> Repository UUID : {EscapeForTMP(uuid.Trim())}");
                report.AppendLine($"<color={colOK}>[OK]</color> Authentication time : {sw.Elapsed.TotalSeconds:F2}s");

                try
                {
                    string rev = (await SvnRunner.RunAsync("info --show-item revision", workingDir, token: token).ConfigureAwait(false)).Trim();
                    report.AppendLine($"<color={colOK}>[OK]</color> Current revision : r{EscapeForTMP(rev)}");
                }
                catch { }

                try
                {
                    string branch = (await SvnRunner.RunAsync("info --show-item relative-url", workingDir, token: token).ConfigureAwait(false)).Trim();
                    report.AppendLine($"<color={colOK}>[OK]</color> Checked-out branch: {EscapeForTMP(branch)}");
                }
                catch { }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                sw.Stop();
                hadErrors = true;
                report.AppendLine($"<color={colERR}>[ERROR]</color> Authentication / remote access failed: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 9 – Working copy
            LogSafe("[DIAG] [9/10] Checking working copy...");
            report.AppendLine($"<color={colSTEP}>[9/10] CHECKING WORKING COPY STATE...</color>");
            try
            {
                string status = await SvnRunner.RunAsync("status", workingDir, token: token).ConfigureAwait(false);
                var lines = status.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);

                if (lines.Any(x => x.StartsWith("L")))
                    report.AppendLine($"<color={colWARN}>[WARN]</color> Locked files detected.");
                if (lines.Any(x => x.StartsWith("C")))
                    report.AppendLine($"<color={colWARN}>[WARN]</color> Conflicts detected.");
                if (lines.Any(x => x.StartsWith("!")))
                    report.AppendLine($"<color={colWARN}>[WARN]</color> Missing files detected.");

                if (!lines.Any(x => x.StartsWith("L") || x.StartsWith("C") || x.StartsWith("!")))
                    report.AppendLine($"<color={colOK}>[OK]</color> Working copy is healthy.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.AppendLine($"<color={colWARN}>[WARN]</color> Could not check working copy state: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            // 10 – Speed
            LogSafe("[DIAG] [10/10] Measuring response speed...");
            report.AppendLine($"<color={colSTEP}>[10/10] TESTING REPOSITORY RESPONSE SPEED...</color>");
            sw.Restart();
            try
            {
                string logOutput = await SvnRunner.RunAsync("log -l 5 --quiet", workingDir, token: token).ConfigureAwait(false);
                sw.Stop();
                int count = logOutput
                    .Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
                    .Count(l => l.StartsWith("r"));
                report.AppendLine($"<color={colOK}>[OK]</color> Fetched {count} revisions in {sw.Elapsed.TotalSeconds:F2}s.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.AppendLine($"<color={colWARN}>[WARN]</color> Speed test failed: {EscapeForTMP(ex.Message)}");
            }
            report.AppendLine();

            report.AppendLine("====================================");
            report.AppendLine(" DIAGNOSTICS COMPLETE");
            report.AppendLine("====================================");
            report.AppendLine(hadErrors
                ? "VERDICT: FAILED – Review the errors above."
                : "VERDICT: HEALTHY – All tests passed successfully.");
            report.AppendLine($"Session Token: {EscapeForTMP(sessionToken)}");

            ShowReport(report.ToString());
        }

        private static string EscapeSvnArg(string arg) => SVNShared.EscapeSvnArg(arg);

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return s ?? string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private void ShowReport(string reportText)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (SVNLogBridge.IsShuttingDown) return;
                foreach (var line in reportText.Split('\n'))
                {
                    string trimmed = line.TrimEnd('\r');
                    if (!string.IsNullOrWhiteSpace(trimmed))
                        SVNLogBridge.LogLine(trimmed, append: true, "DIAG");
                }
                SVNLogBridge.FlushImmediate();
            });
        }

        private void LogBoth(string msg)
        {
            if (SVNLogBridge.IsShuttingDown) return;

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (SVNLogBridge.IsShuttingDown) return;
                SVNLogBridge.LogLine(msg);
                if (svnUI?.ResolveLogConsole != null)
                    SVNLogBridge.UpdateUIField(svnUI.ResolveLogConsole, msg, "RESOLVE", true);
            });
        }

        public async void ExportRevision(string revision, string relativePath = "")
        {
            if (IsInactive()) return;

            try
            {
                await ExportRevisionAsync(revision, relativePath).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Export Critical Error:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        public async Task ExportRevisionAsync(string revision, string relativePath = "")
        {
            if (IsInactive()) return;

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            {
                LogSafe("<color=#FFAA00>Error:</color> Working Directory is not set or does not exist!");
                return;
            }

            if (string.IsNullOrWhiteSpace(revision))
            {
                LogSafe("<color=yellow>Warning:</color> No revision specified for export.");
                return;
            }

            string rev = revision.Trim().TrimStart('r', 'R');
            if (!Regex.IsMatch(rev, @"^\d+(:\d+)?$"))
            {
                LogSafe("<color=#FFAA00>Error:</color> Invalid revision format (expected: 150 or 140:150).");
                return;
            }

            if (!await TryAcquireLockAsync().ConfigureAwait(false))
            {
                if (!IsInactive())
                    LogSafe("<color=#FFAA00>Export:</color> another SVNExternal operation is running. Please wait.");
                return;
            }

            _lastExportSucceeded = false;

            try
            {
                string[] paths;
                using (EnterDialogScope())
                    paths = StandaloneFileBrowser.OpenFolderPanel("Select Export Destination Directory", root, false);

                if (paths == null || paths.Length == 0 || string.IsNullOrEmpty(paths[0]))
                {
                    LogSafe("Export revision canceled.");
                    return;
                }

                string exportFolder = NormalizePath(paths[0]);
                string pegRev = rev.Contains(':') ? rev.Split(':')[1] : rev;

                string sourceArg;
                if (!string.IsNullOrWhiteSpace(svnManager?.RepositoryUrl))
                {
                    string baseUrl = svnManager.RepositoryUrl.TrimEnd('/');
                    string cleanRel = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
                    sourceArg = string.IsNullOrEmpty(cleanRel)
                        ? $"{baseUrl}@{pegRev}"
                        : $"{baseUrl}/{cleanRel}@{pegRev}";
                }
                else
                {
                    string localSource = string.IsNullOrEmpty(relativePath)
                        ? root
                        : NormalizePath(Path.Combine(root, relativePath));
                    sourceArg = $"{localSource}@{pegRev}";
                }

                LogSafe($"<color=green>Exporting</color> revision r{EscapeForTMP(rev)} to: {EscapeForTMP(exportFolder)}...");

                string cmd =
                    $"export -r {rev} \"{EscapeSvnArg(sourceArg)}\" \"{EscapeSvnArg(exportFolder)}\" --force";

                await SvnRunner.RunAsync(cmd, root).ConfigureAwait(false);

                _lastExportSucceeded = true;

                LogSafe(
                    $"<color=green>Export Success:</color> Revision r{EscapeForTMP(rev)} exported successfully to {EscapeForTMP(exportFolder)}");

                try { OpenFolderInFileManager(exportFolder); }
                catch { }
            }
            catch (Exception ex)
            {
                LogSafe($"<color=#FFAA00>Export Error:</color> {EscapeForTMP(ex.Message)}");
            }
            finally
            {
                ReleaseLockSafe();
            }
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            return path.Replace('\\', '/').TrimEnd('/');
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            ReleaseLockSafe();
            try { _processingLock.Dispose(); } catch { }
            GC.SuppressFinalize(this);
        }
    }
}
