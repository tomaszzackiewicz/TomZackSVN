using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEngine;

namespace SVN.Core
{
    public static class SvnRunner
    {
        private static string _keyPath = "";
        private static int _shutdownNowDone;
        private static readonly AsyncReaderWriterLock _svnLock = new();

        public static event Action<bool> OnProcessingStateChanged;
        public static event Action<string> OnOperationError;

        private static int _activeOperationsCount = 0;
        private static bool _processingState = false;
        private static readonly object _processingLock = new();
        private static readonly SemaphoreSlim _infoFetchLock = new SemaphoreSlim(1, 1);
        private static CancellationTokenSource _warmUpCts;

        private static readonly Dictionary<string, (string output, DateTime time)> _infoCache = new();
        private static readonly TimeSpan InfoCacheDuration = TimeSpan.FromSeconds(2);
        private static readonly object _infoCacheLock = new();
        private static int _warmUpStarted;

        //public static string SshOptions { get; set; } = "-o ServerAliveInterval=15 -o ServerAliveCountMax=10 -o IPQoS=throughput -o ConnectionAttempts=3";
        public static string SshOptions { get; set; } = "-o ServerAliveInterval=15 -o ServerAliveCountMax=10";

        public static string KeyPath
        {
            get => string.IsNullOrEmpty(_keyPath)
                ? (_keyPath = SVNPrefs.GetString("SVN_SSHKeyPath", ""))
                : _keyPath;
            set
            {
                _keyPath = value ?? "";
                SVNPrefs.SetString("SVN_SSHKeyPath", _keyPath);
            }
        }

        public static int ActiveOperationsCount
        {
            get { lock (_processingLock) { return _activeOperationsCount; } }
        }

        private static void IncrementOperations()
        {
            bool notify = false;

            lock (_processingLock)
            {
                _activeOperationsCount++;
                if (!_processingState)
                {
                    _processingState = true;
                    notify = true;
                }
            }

            if (notify)
            {
                SVNLogBridge.LogToOutput("<color=#00FFAA>[SVN]</color> Processing START");
                InvokeProcessingStateChanged(true);
            }
        }

        private static void DecrementOperations()
        {
            bool notify = false;

            lock (_processingLock)
            {
                _activeOperationsCount--;
                if (_activeOperationsCount < 0)
                    _activeOperationsCount = 0;

                if (_processingState && _activeOperationsCount == 0)
                {
                    _processingState = false;
                    notify = true;
                }
            }

            if (notify)
            {
                SVNLogBridge.LogToOutput("<color=#FFCC00>[SVN]</color> Processing END");
                InvokeProcessingStateChanged(false);
            }
        }

        private static string BuildSshEnvironmentString(string keyPath)
        {
            const string baseCmd =
                "ssh -o IdentitiesOnly=yes" +
                " -o StrictHostKeyChecking=accept-new" +
                " -o BatchMode=yes" +
                " -o LogLevel=QUIET" +
                " -o PreferredAuthentications=publickey" +
                " -o PubkeyAuthentication=yes" +
                " -o PasswordAuthentication=no" +
                " -o ChallengeResponseAuthentication=no" +
                " -o HostbasedAuthentication=no" +
                " -o GSSAPIAuthentication=no" +
                " -o CanonicalizeHostname=no" +
                " -o UpdateHostKeys=no" +
                " -o ClearAllForwardings=yes" +
                " -o ForwardAgent=no" +
                " -o RequestTTY=no" +
                " -o AddressFamily=inet" +
                " -o ConnectTimeout=10" +
                " -o ConnectionAttempts=1" +
                " -o IPQoS=none";
            var sb = new StringBuilder(baseCmd);

            if (!string.IsNullOrWhiteSpace(keyPath))
            {
                string safeKeyPath = keyPath
                    .Replace("\r", string.Empty)
                    .Replace("\n", string.Empty)
                    .Replace("\"", string.Empty)
                    .Replace('\\', '/')
                    .Trim();

                if (safeKeyPath.Length > 0)
                    sb.Append(" -i \"").Append(safeKeyPath).Append('"');
            }

            if (!string.IsNullOrWhiteSpace(SshOptions))
            {
                string safeOptions = SshOptions
                    .Replace("\r", " ")
                    .Replace("\n", " ")
                    .Trim();

                if (safeOptions.Length > 0)
                    sb.Append(' ').Append(safeOptions);
            }

            return sb.ToString();
        }

        public static void WarmUpProcessInBackground()
        {
            if (Interlocked.Exchange(ref _warmUpStarted, 1) == 1)
                return;
            if (SVNLogBridge.IsShuttingDown)
                return;

            // FIX: KeyPath czytamy na watku wywolujacym (Awake, main thread).
            // Getter przy pustym _keyPath czyta SVNPrefs, a z watku puli
            // czeka na dispatcher, co kosztowalo 100 ms w LoadProjectCore
            // i wydluzalo warmup. Tu prefsy ida bezposrednio.
            try { _ = KeyPath; } catch { }

            var cts = new CancellationTokenSource();
            _warmUpCts = cts;

            _ = Task.Run(async () =>
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    var statusArgs = SplitArguments("status --ignore-externals");
                    _ = BuildSafeArguments(statusArgs);
                    _ = IsWriteCommand(statusArgs);
                    _ = BuildSshEnvironmentString(_keyPath);

                    cts.Token.ThrowIfCancellationRequested();

                    await _svnLock.EnterReadAsync(cts.Token).ConfigureAwait(false);
                    _svnLock.ExitRead();

                    cts.Token.ThrowIfCancellationRequested();

                    // FIX: token zamiast CancellationToken.None. Pierwsza
                    // prawdziwa operacja kasuje warmup i zabija ten proces,
                    // zeby status nie konkurowal z svn --version o CPU
                    // i zimny start binarek.
                    await ExecuteRawProcessAsync(
                        new List<string> { "--version", "--quiet" },
                        Path.GetTempPath(),
                        null,
                        null,
                        cts.Token).ConfigureAwait(false);

                    Interlocked.CompareExchange(ref _warmUpCts, null, cts);

                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogWarning(
                            $"[PERF] SvnRunner warmup total={watch.ElapsedMilliseconds} ms");
                }
                catch (OperationCanceledException)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogWarning(
                            $"[PERF] SvnRunner warmup cancelled by real op total={watch.ElapsedMilliseconds} ms");
                }
                catch
                {
                    // Rozgrzewka jest opcjonalna, blad nie moze niczego wywalic.
                }
            });
        }

        private static void CancelWarmUpProcess()
        {
            var cts = Interlocked.Exchange(ref _warmUpCts, null);
            if (cts == null)
                return;

            // Bez Dispose: ExecuteRawProcessAsync moze jeszcze rejestrowac
            // sie na tokenie, a cts i tak zbierze GC po zakonczeniu warmupu.
            try { cts.Cancel(); } catch { }
        }

        private static void InvokeProcessingStateChanged(bool state)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            var handlers = OnProcessingStateChanged?.GetInvocationList();
            if (handlers == null) return;
            foreach (var h in handlers)
            {
                try { ((Action<bool>)h).Invoke(state); }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogErrorToOutput($"[SVN] Event handler error: {ex.Message}");
                }
            }
        }

        private static string BuildSafeArguments(IEnumerable<string> args)
        {
            var escaped = new List<string>();

            foreach (var arg in args)
            {
                if (arg != null && arg.Length > 32000)
                    throw new ArgumentException("Argument too long for safe process execution.");

                escaped.Add(string.IsNullOrEmpty(arg) ? "\"\"" : EscapeSingleArgument(arg));
            }

            return string.Join(" ", escaped);
        }

        private static string EscapeSingleArgument(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";

            bool needsQuotes = arg.Contains(' ') || arg.Contains('"') || arg.Contains('\t') || arg.EndsWith("\\");
            if (!needsQuotes) return arg;

            var sb = new StringBuilder(arg.Length + 8);
            int backslashes = 0;

            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"')
                {
                    // Podwoić backslashe + dodać escape przed cudzysłowem
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                    continue;
                }

                sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }

            // Kluczowe: końcowe backslashe muszą być podwojone przed zamykającym cudzysłowem
            sb.Append('\\', backslashes * 2);

            return "\"" + sb + "\"";
        }

        private static bool IsWriteCommand(IEnumerable<string> args)
        {
            if (args == null) return false;

            string command = args.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a) && !a.StartsWith("-"));

            if (string.IsNullOrEmpty(command))
                return false;

            command = command.ToLowerInvariant();

            if (WriteCommands.Contains(command)) return true;
            if (ReadCommands.Contains(command)) return false;

            // Domyślnie traktujemy nieznane komendy jako write (bezpieczniejsze)
            return true;
        }

        private static List<string> SplitArguments(string command)
        {
            var args = new List<string>();
            if (string.IsNullOrWhiteSpace(command)) return args;

            int i = 0, n = command.Length;
            while (i < n)
            {
                while (i < n && char.IsWhiteSpace(command[i])) i++;
                if (i >= n) break;

                var current = new StringBuilder();
                bool inQuotes = false;
                bool hasContent = false;

                while (i < n)
                {
                    char c = command[i];

                    if (c == '"')
                    {
                        inQuotes = !inQuotes;
                        hasContent = true;
                        i++;
                    }
                    else if (c == '\\')
                    {
                        int bs = 0, j = i;
                        while (j < n && command[j] == '\\') { bs++; j++; }

                        if (j < n && command[j] == '"')
                        {
                            current.Append('\\', bs / 2);
                            if (bs % 2 == 1)
                            {
                                current.Append('"');
                                hasContent = true;
                                i = j + 1;
                            }
                            else
                            {
                                i = j;
                            }
                        }
                        else
                        {
                            current.Append('\\', bs);
                            hasContent = true;
                            i = j;
                        }
                    }
                    else if (!inQuotes && char.IsWhiteSpace(c))
                    {
                        break;
                    }
                    else
                    {
                        current.Append(c);
                        hasContent = true;
                        i++;
                    }
                }

                if (hasContent) args.Add(current.ToString());
            }
            return args;
        }

        #region Core Execution Engines

        private static async Task<(string output, string error, int exitCode)> ExecuteRawProcessAsync(
    List<string> args, string workingDir, Action<string> stdoutCb, Action<string> stderrCb, CancellationToken token)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "svn",
                WorkingDirectory = Path.GetFullPath((workingDir ?? string.Empty).Trim()),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                Arguments = BuildSafeArguments(args)
            };
            psi.EnvironmentVariables["SVN_SSH"] = BuildSshEnvironmentString(KeyPath);

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            SvnProcessTracker.Register(process);

            var stdoutSb = new StringBuilder(4096);
            var stderrSb = new StringBuilder(1024);
            var stdoutLock = new object();
            var stderrLock = new object();

            try
            {
                if (!process.Start())
                    throw new Exception("Failed to start SVN process.");

                using var killOnCancel = token.Register(() =>
                {
                    try { SvnProcessTracker.Kill(process); } catch { }
                });

                var stdoutPump = PumpStreamAsync(
                    process.StandardOutput.BaseStream,
                    stdoutSb, stdoutLock,
                    segment =>
                    {
                        if (SVNLogBridge.IsShuttingDown) return;
                        try { stdoutCb?.Invoke(segment); }
                        catch (Exception ex) { SVNLogBridge.LogErrorToOutput($"[SVN] stdout callback error: {ex.Message}"); }
                    },
                    isStderr: false,
                    token);

                var stderrPump = PumpStreamAsync(
                    process.StandardError.BaseStream,
                    stderrSb, stderrLock,
                    segment =>
                    {
                        if (IsSshBannerNoise(segment) || SVNLogBridge.IsShuttingDown) return;
                        try { stderrCb?.Invoke(segment); }
                        catch (Exception ex) { SVNLogBridge.LogErrorToOutput($"[SVN] stderr callback error: {ex.Message}"); }
                    },
                    isStderr: true,
                    token);

                await Task.WhenAll(
                    WaitForExitAsync(process, token),
                    stdoutPump,
                    stderrPump).ConfigureAwait(false);

                string stdout, stderr;
                lock (stdoutLock) stdout = stdoutSb.ToString();
                lock (stderrLock) stderr = stderrSb.ToString();

                return (stdout.TrimEnd('\r', '\n'), stderr.TrimEnd('\r', '\n'), process.ExitCode);
            }
            catch (OperationCanceledException)
            {
                try { SvnProcessTracker.Kill(process); } catch { }
                throw;
            }
            finally
            {
                try { SvnProcessTracker.Unregister(process); } catch { }
            }
        }

        private static async Task<(string output, string error, int exitCode)> ExecuteSvnProcessAsync(
    List<string> argList, string workingDir, bool retryOnLock, Action<string> stdoutCb, Action<string> stderrCb, bool throwOnError, string logPrefix, CancellationToken token)
        {
            // FIX: prawdziwa operacja ma pierwszenstwo przed rozgrzewka.
            CancelWarmUpProcess();

            string safeArgs = BuildSafeArguments(argList);
            if (!SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogToOutput($"[SVN QUEUE]{(!string.IsNullOrEmpty(logPrefix) ? " " + logPrefix : "")} Waiting: svn {safeArgs}");

            bool write = IsWriteCommand(argList);
            bool networkRetrySafe = IsNetworkRetrySafe(argList);

            if (write) await _svnLock.EnterWriteAsync(token).ConfigureAwait(false);
            else await _svnLock.EnterReadAsync(token).ConfigureAwait(false);

            try
            {
                IncrementOperations();
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogToOutput($"[SVN QUEUE]{(!string.IsNullOrEmpty(logPrefix) ? " " + logPrefix : "")} Acquired: svn {safeArgs}");

                bool hasExplicitWorkingDir = !string.IsNullOrWhiteSpace(workingDir);
                string resolvedWorkingDir = hasExplicitWorkingDir
                    ? Path.GetFullPath(workingDir.Trim())
                    : Path.GetTempPath();

                var finalArgs = new List<string>(argList);
                if (!finalArgs.Contains("--non-interactive")) finalArgs.Add("--non-interactive");
                if (!finalArgs.Contains("--trust-server-cert")) finalArgs.Add("--trust-server-cert");

                const int MaxNetworkRetries = 2;
                bool lockRetryUsed = false;
                int netRetries = 0;

                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    var (output, error, exitCode) = await ExecuteRawProcessAsync(finalArgs, resolvedWorkingDir, stdoutCb, stderrCb, token).ConfigureAwait(false);

                    if (exitCode == 0 && !string.IsNullOrWhiteSpace(error) && !SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogToOutput($"[SvnRunner]{(!string.IsNullOrEmpty(logPrefix) ? " " + logPrefix : "")} svn warning: {NormalizeForLog(error.Trim())}");

                    if (exitCode == 0)
                    {
                        string switchCmd = argList.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a) && !a.StartsWith("-"));
                        if (switchCmd != null &&
                            (switchCmd.Equals("switch", StringComparison.OrdinalIgnoreCase) ||
                             switchCmd.Equals("sw", StringComparison.OrdinalIgnoreCase) ||
                             switchCmd.Equals("relocate", StringComparison.OrdinalIgnoreCase)))
                        {
                            InvalidateInfoCache(hasExplicitWorkingDir ? resolvedWorkingDir : null);
                        }

                        if (!SVNLogBridge.IsShuttingDown)
                            SVNLogBridge.LogToOutput($"[SvnRunner]{(!string.IsNullOrEmpty(logPrefix) ? " " + logPrefix : "")} Completed (exit code {exitCode}).");
                        return (output, error, exitCode);
                    }

                    bool isLockError =
                        error.IndexOf("E155004", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("E155037", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        error.IndexOf("is locked", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (isLockError && retryOnLock && !lockRetryUsed)
                    {
                        lockRetryUsed = true;
                        if (write && hasExplicitWorkingDir)
                        {
                            if (!SVNLogBridge.IsShuttingDown)
                                SVNLogBridge.LogErrorToOutput("[SvnRunner] Lock detected. Running Cleanup...");
                            var cleanupArgs = new List<string> { "cleanup", "--non-interactive", "--trust-server-cert" };
                            await ExecuteRawProcessAsync(cleanupArgs, resolvedWorkingDir, null, null, token).ConfigureAwait(false);
                            if (!SVNLogBridge.IsShuttingDown)
                                SVNLogBridge.LogToOutput("<color=green>[SVN]</color> Cleanup completed. Retrying...");
                        }
                        else
                        {
                            if (!SVNLogBridge.IsShuttingDown)
                                SVNLogBridge.LogToOutput("[SvnRunner] Lock detected on read-only op. Waiting 500ms before retry...");
                            await Task.Delay(500, token).ConfigureAwait(false);
                        }
                        continue;
                    }

                    if (networkRetrySafe && netRetries < MaxNetworkRetries &&
                        !token.IsCancellationRequested && IsTransientNetworkError(error))
                    {
                        netRetries++;
                        int delayMs = 2000 * netRetries;

                        if (!SVNLogBridge.IsShuttingDown)
                        {
                            SVNLogBridge.LogToOutput(
                                $"<color=yellow><b>[SvnRunner]</b> Connection dropped — retry {netRetries}/{MaxNetworkRetries} in {delayMs / 1000}s" +
                                (write ? " (svn resumes where it stopped)." : ".") + "</color>");
                        }

                        await Task.Delay(delayMs, token).ConfigureAwait(false);

                        if (write && hasExplicitWorkingDir)
                        {
                            try
                            {
                                var cleanupArgs = new List<string> { "cleanup", "--non-interactive", "--trust-server-cert" };
                                await ExecuteRawProcessAsync(cleanupArgs, resolvedWorkingDir, null, null, token).ConfigureAwait(false);
                            }
                            catch { /* best-effort */ }
                        }
                        continue;
                    }

                    if (throwOnError)
                    {
                        string diagnostic =
                            error.IndexOf("E170013", StringComparison.OrdinalIgnoreCase) >= 0 || error.IndexOf("can't connect", StringComparison.OrdinalIgnoreCase) >= 0
                                ? " [Connection/URL issue]"
                                : error.IndexOf("E215004", StringComparison.OrdinalIgnoreCase) >= 0
                                    ? " [Authorization/Password error]"
                                    : string.Empty;

                        string errText = string.IsNullOrWhiteSpace(error) ? "(no error output)" : error;
                        string fullError = $"SVN Error (Code {exitCode}): {NormalizeForLog(errText)}{diagnostic}";

                        if (!SVNLogBridge.IsShuttingDown)
                        {
                            SVNLogBridge.LogErrorToOutput(fullError);
                            InvokeOnOperationError(fullError);
                        }

                        throw new Exception(fullError);
                    }

                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogToOutput($"[SvnRunner]{(!string.IsNullOrEmpty(logPrefix) ? " " + logPrefix : "")} Completed (exit code {exitCode}).");
                    return (output, error, exitCode);
                }
            }
            catch (OperationCanceledException)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogToOutput("<color=#FFD700>[CANCEL]</color> SVN operation canceled.");
                throw;
            }
            finally
            {
                try { if (write) _svnLock.ExitWrite(); else _svnLock.ExitRead(); }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogErrorToOutput($"[SvnRunner] Lock release failed: {ex.Message}");
                }
                DecrementOperations();
            }
        }

        private static async Task PumpStreamAsync(
    Stream stream,
    StringBuilder accumulator,
    object accumulatorLock,
    Action<string> onSegment,
    bool isStderr,
    CancellationToken token)
        {
            using var reader = new StreamReader(
                stream,
                new UTF8Encoding(false),
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4096,
                leaveOpen: true);

            var buffer = new char[4096];
            var current = new StringBuilder(256);

            long lastEmitTicks = DateTime.UtcNow.Ticks;
            long intervalTicks = TimeSpan.FromMilliseconds(300).Ticks;

            bool skipNextLF = false;

            while (true)
            {
                token.ThrowIfCancellationRequested();

                int read;

                try
                {
                    read = await reader.ReadAsync(
                        buffer,
                        0,
                        buffer.Length).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (IOException)
                {
                    break;
                }

                if (read <= 0)
                    break;

                bool emittedTerminatedSegment = false;

                for (int i = 0; i < read; i++)
                {
                    char c = buffer[i];

                    if (skipNextLF)
                    {
                        skipNextLF = false;

                        if (c == '\n')
                            continue;
                    }

                    if (c == '\r')
                    {
                        EmitSegment(
                            current,
                            accumulator,
                            accumulatorLock,
                            onSegment,
                            isStderr);

                        skipNextLF = true;
                        emittedTerminatedSegment = true;
                        continue;
                    }

                    if (c == '\n')
                    {
                        EmitSegment(
                            current,
                            accumulator,
                            accumulatorLock,
                            onSegment,
                            isStderr);

                        emittedTerminatedSegment = true;
                        continue;
                    }

                    current.Append(c);
                }

                if (!emittedTerminatedSegment && current.Length > 0)
                {
                    long now = DateTime.UtcNow.Ticks;

                    if (now - lastEmitTicks >= intervalTicks)
                    {
                        string snapshot = current.ToString();

                        if (!(isStderr && IsSshBannerNoise(snapshot)))
                            onSegment?.Invoke(snapshot);

                        lastEmitTicks = now;
                    }
                }

                if (emittedTerminatedSegment)
                    lastEmitTicks = DateTime.UtcNow.Ticks;
            }

            token.ThrowIfCancellationRequested();

            if (current.Length > 0)
            {
                EmitSegment(
                    current,
                    accumulator,
                    accumulatorLock,
                    onSegment,
                    isStderr);
            }
        }

        private static void EmitSegment(
     StringBuilder current,
     StringBuilder accumulator,
     object accumulatorLock,
     Action<string> onSegment,
     bool isStderr)
        {
            if (current.Length == 0) return;

            string segment = current.ToString();
            current.Clear();

            if (isStderr && IsSshBannerNoise(segment)) return;

            if (IsTransmittingProgress(segment))
            {
                onSegment?.Invoke(segment);
                return;
            }

            onSegment?.Invoke(segment);

            lock (accumulatorLock)
                accumulator.AppendLine(segment);
        }

        private static bool IsTransmittingProgress(string s)
        {
            return s != null && s.StartsWith("Transmitting file data", StringComparison.Ordinal);
        }

        #endregion

        #region Public API Methods

        public static async Task<string> RunAsync(string command, string workingDir, bool retryOnLock = true, CancellationToken token = default)
        {
            return await RunAsync(SplitArguments(command), workingDir, retryOnLock, token).ConfigureAwait(false);
        }

        public static async Task<string> RunAsync(IEnumerable<string> args, string workingDir, bool retryOnLock = true, CancellationToken token = default)
        {
            var result = await ExecuteSvnProcessAsync(args.ToList(), workingDir, retryOnLock, null, null, true, "", token).ConfigureAwait(false);
            return result.output;
        }

        public static async Task<(string output, string error, int exitCode)> RunDetailedAsync(
            string command, string workingDir, bool retryOnLock = true, bool throwOnError = false, CancellationToken token = default)
        {
            return await RunDetailedAsync(SplitArguments(command), workingDir, retryOnLock, throwOnError, token).ConfigureAwait(false);
        }

        public static async Task<(string output, string error, int exitCode)> RunDetailedAsync(
            IEnumerable<string> args, string workingDir, bool retryOnLock = true, bool throwOnError = false, CancellationToken token = default)
        {
            return await ExecuteSvnProcessAsync(args.ToList(), workingDir, retryOnLock, null, null, throwOnError, "DETAIL", token).ConfigureAwait(false);
        }

        public static async Task<string> RunLiveAsync(string args, string workingDir, Action<string> onLineReceived, CancellationToken token = default)
        {
            return await RunLiveAsync(SplitArguments(args), workingDir, onLineReceived, token).ConfigureAwait(false);
        }

        public static async Task<string> RunLiveAsync(
    IEnumerable<string> args,
    string workingDir,
    Action<string> onLineReceived,
    CancellationToken token = default)
        {
            Action<string> synchronizedCallback =
                CreateSynchronizedCallback(onLineReceived);

            Action<string> stdout = line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                    synchronizedCallback?.Invoke(line);
            };

            Action<string> stderr = line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    synchronizedCallback?.Invoke(
                        $"[SVN ERROR] {line}");
                }
            };

            var result = await ExecuteSvnProcessAsync(
                args.ToList(),
                workingDir,
                false,
                stdout,
                stderr,
                true,
                "LIVE",
                token).ConfigureAwait(false);

            return result.output;
        }

        public static async Task<int> RunStreamedAsync(string arguments, string workingDirectory, Action<string> onOutput, CancellationToken token)
        {
            return await RunStreamedAsync(SplitArguments(arguments), workingDirectory, onOutput, token).ConfigureAwait(false);
        }

        public static async Task<int> RunStreamedAsync(IEnumerable<string> args, string workingDirectory, Action<string> onOutput, CancellationToken token)
        {
            Action<string> stdout = (line) => onOutput?.Invoke(line);
            Action<string> stderr = (line) => onOutput?.Invoke($"<color=#FFAA00>{NormalizeForLog(line)}</color>");

            var result = await ExecuteSvnProcessAsync(args.ToList(), workingDirectory, false, stdout, stderr, false, "STREAMED", token).ConfigureAwait(false);
            return result.exitCode;
        }

        public static async Task<int> RunStreamedLiveAsync(string arguments, string workingDirectory, Action<string> onOutput, CancellationToken token)
        {
            return await RunStreamedLiveAsync(SplitArguments(arguments), workingDirectory, onOutput, token).ConfigureAwait(false);
        }

        public static async Task<int> RunStreamedLiveAsync(IEnumerable<string> args, string workingDirectory, Action<string> onOutput, CancellationToken token)
        {
            Action<string> stdout = (line) => onOutput?.Invoke(line);
            
            Action<string> stderr = (line) => onOutput?.Invoke($"<color=#FFAA00>{NormalizeForLog(line)}</color>");

            var result = await ExecuteSvnProcessAsync(args.ToList(), workingDirectory, false, stdout, stderr, false, "LIVE STREAMED", token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            return result.exitCode;
        }

        #endregion

        #region Utility Methods

        private static async Task WaitForExitAsync(Process process, CancellationToken token)
        {
            if (process == null) return;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler handler = (s, e) => tcs.TrySetResult(true);
            process.Exited += handler;
            try
            {
                if (process.HasExited) { tcs.TrySetResult(true); return; }
                using (token.Register(() => tcs.TrySetCanceled(token)))
                {
                    await tcs.Task.ConfigureAwait(false);
                }
            }
            finally { process.Exited -= handler; }
        }

        public static async Task WaitForSemaphoreFreeAsync(CancellationToken token = default)
        {
            await _svnLock.EnterWriteAsync(token).ConfigureAwait(false);
            _svnLock.ExitWrite();
        }

        public static async Task<string> GetInfoAsync(string workingDir, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                throw new ArgumentException("Working directory cannot be null or empty.", nameof(workingDir));

            string cleanWd = Path.GetFullPath(workingDir.Trim());
            DateTime nowUtc = DateTime.UtcNow;

            lock (_infoCacheLock)
            {
                if (_infoCache.Count > 32)
                {
                    var keysToRemove = new List<string>();
                    foreach (var kvp in _infoCache)
                    {
                        if (nowUtc - kvp.Value.time >= InfoCacheDuration)
                            keysToRemove.Add(kvp.Key);
                    }

                    for (int i = 0; i < keysToRemove.Count; i++)
                        _infoCache.Remove(keysToRemove[i]);
                }

                if (_infoCache.TryGetValue(cleanWd, out var cached) && nowUtc - cached.time < InfoCacheDuration)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogLine($"<color={SVNColors.Header}>[SVN CACHE]</color> Using cached svn info", false);
                    return cached.output;
                }
            }

            await _infoFetchLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                lock (_infoCacheLock)
                {
                    if (_infoCache.TryGetValue(cleanWd, out var cached) && DateTime.UtcNow - cached.time < InfoCacheDuration)
                        return cached.output;
                }

                string result = await RunAsync("info", cleanWd, true, token).ConfigureAwait(false);

                lock (_infoCacheLock)
                {
                    _infoCache[cleanWd] = (result, DateTime.UtcNow);
                }

                return result;
            }
            finally
            {
                _infoFetchLock.Release();
            }
        }

        private static readonly HashSet<string> WriteCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "update", "up",
            "checkout", "co",
            "commit", "ci",
            "add",
            "delete", "del", "remove", "rm",
            "move", "mv", "rename", "ren",
            "copy", "cp",
            "mkdir",
            "revert",
            "lock", "unlock",
            "switch", "sw",
            "relocate",
            "merge",
            "resolve",
            "propset", "ps",
            "propdel", "pd",
            "propedit", "pe",
            "changelist", "cl",
            "patch",
            "cleanup",
            "upgrade",
            "import", "export",
            "shelve", "unshelve",
            "shelf-save", "shelf-restore", "shelf-drop",
            "absorb"
        };

        private static readonly HashSet<string> ReadCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "status", "st", "stat",
            "info", "auth",
            "ls", "list",
            "log",
            "diff", "di",
            "blame", "annotate", "praise",
            "cat",
            "propget", "pget", "pg",
            "proplist", "plist", "pl",
            "mergeinfo",
            "youngest",
            "help", "h",
            "version",
            "shelf-list", "shelf-diff", "shelf-log"
        };

        #region === NEW: Network resilience (transient errors + SSH banner noise) ===

        private static readonly string[] TransientNetworkMarkers =
        {
    "E210002",
    "E175002",
    "E175012",
    "connection reset",
    "connection closed unexpectedly",
    "connection timed out",
    "client_loop: send disconnect",
    "broken pipe"
};

        public static bool IsTransientNetworkError(string errorText)
        {
            if (string.IsNullOrWhiteSpace(errorText)) return false;

            foreach (var marker in TransientNetworkMarkers)
            {
                if (errorText.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static readonly string[] BannerPhrases =
        {
    "restricted access system",
    "unauthorized access is strictly prohibited",
    "subject to prosecution",
    "you consent to monitoring",
    "recording of all activity"
};

        private static bool IsSshBannerNoise(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;

            string t = line.Trim();

            // Linie złożone wyłącznie z * lub @
            string compact = t.Replace(" ", "");
            if (compact.Length >= 8 && compact.All(c => c == '*' || c == '@'))
                return true;

            foreach (var phrase in BannerPhrases)
            {
                if (t.IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static readonly HashSet<string> NetworkRetrySafeCommands = new(StringComparer.OrdinalIgnoreCase)
{
    "update", "up", "switch", "sw", "checkout"
};

        private static bool IsNetworkRetrySafe(List<string> argList)
        {
            string command = argList?.FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a) && !a.StartsWith("-"));

            if (string.IsNullOrEmpty(command)) return false;

            return NetworkRetrySafeCommands.Contains(command) ||
                   ReadCommands.Contains(command);
        }

        #endregion

        public static string ForceCleanPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;

            var sb = new StringBuilder(path.Length);
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (!char.IsControl(c) || c == ' ')
                    sb.Append(c);
            }

            return sb.ToString().Trim();
        }

        public static void BuildTreeString(
            string currentDir,
            string rootDir,
            int indent,
            Dictionary<string, (string status, string size)> statusDict,
            StringBuilder sb,
            SvnStats stats,
            HashSet<string> expandedPaths,
            List<bool> parentIsLast,
            bool showIgnored,
            HashSet<string> foldersWithRelevantContent)
        {
            if (statusDict == null || expandedPaths == null || foldersWithRelevantContent == null || parentIsLast == null)
                return;

            string normRootDir = rootDir.Replace('\\', '/').TrimEnd('/');
            string normCurrentDir = currentDir.Replace('\\', '/').TrimEnd('/');

            string currentRelDir = "";
            if (normCurrentDir.Length > normRootDir.Length)
            {
                currentRelDir = normCurrentDir.Substring(normRootDir.Length).TrimStart('/').Replace('\\', '/');
            }

            var combinedEntries = new HashSet<string>();

            if (Directory.Exists(normCurrentDir))
            {
                try
                {
                    foreach (var fsEntry in Directory.GetFileSystemEntries(normCurrentDir))
                    {
                        string cleanFsEntry = fsEntry.Replace('\\', '/');
                        if (!cleanFsEntry.EndsWith(".meta") && !cleanFsEntry.EndsWith("/.svn") && !cleanFsEntry.EndsWith("\\.svn"))
                            combinedEntries.Add(cleanFsEntry);
                    }
                }
                catch { }
            }

            foreach (var kvp in statusDict)
            {
                string svnPath = kvp.Key.Replace('\\', '/').Trim('/');
                int lastSlash = svnPath.LastIndexOf('/');
                string svnParent = (lastSlash == -1) ? "" : svnPath.Substring(0, lastSlash);

                if (string.Equals(svnParent, currentRelDir, StringComparison.OrdinalIgnoreCase))
                {
                    string fullPath = $"{normRootDir}/{svnPath}";
                    combinedEntries.Add(fullPath);
                }
            }

            foreach (var fPath in foldersWithRelevantContent)
            {
                string f = fPath.Replace('\\', '/').Trim('/');
                int lastSlash = f.LastIndexOf('/');
                string fParent = (lastSlash == -1) ? "" : f.Substring(0, lastSlash);

                if (string.Equals(fParent, currentRelDir, StringComparison.OrdinalIgnoreCase))
                {
                    string fullPath = $"{normRootDir}/{f}";
                    combinedEntries.Add(fullPath);
                }
            }

            var sortedEntries = combinedEntries.ToList();
            sortedEntries.Sort((a, b) =>
            {
                bool aIsDir = Directory.Exists(a) || string.IsNullOrEmpty(Path.GetExtension(a));
                bool bIsDir = Directory.Exists(b) || string.IsNullOrEmpty(Path.GetExtension(b));
                if (aIsDir != bIsDir) return aIsDir ? -1 : 1;
                return string.CompareOrdinal(a, b);
            });

            for (int i = 0; i < sortedEntries.Count; i++)
            {
                string entry = sortedEntries[i];
                string name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name) || name == ".svn" || name.EndsWith(".meta")) continue;

                string relPath = entry.Length > normRootDir.Length
                    ? entry.Substring(normRootDir.Length).TrimStart('/')
                    : "";
                relPath = relPath.Replace('\\', '/');

                string status = "";
                string sizeDisplay = "";
                if (statusDict.TryGetValue(relPath, out var statusTuple))
                {
                    status = statusTuple.status;
                    sizeDisplay = statusTuple.size;
                }

                bool isDirectory = Directory.Exists(entry) || foldersWithRelevantContent.Contains(relPath);
                bool isLast = (i == sortedEntries.Count - 1);

                if (!showIgnored)
                {
                    if (status == "I") continue;
                    if (isDirectory)
                    {
                        if (string.IsNullOrEmpty(status) && !foldersWithRelevantContent.Contains(relPath) && !expandedPaths.Contains(relPath))
                            continue;
                    }
                    else if (string.IsNullOrEmpty(status)) continue;
                }

                if (!isDirectory)
                {
                    if (status != "" && status != "I")
                    {
                        stats.FileCount++;
                        if (status == "M") stats.ModifiedCount++;
                        else if (status == "A" || status == "?") stats.NewFilesCount++;
                        else if (status == "C") stats.ConflictsCount++;
                        else if (status == "!" || status == "D") stats.DeletedCount++;
                    }
                }
                else
                {
                    stats.FolderCount++;
                    if (status == "!" || status == "D") stats.DeletedCount++;
                }

                for (int j = 0; j < indent - 1; j++)
                {
                    bool isLastParent = j < parentIsLast.Count && parentIsLast[j];
                    sb.Append(isLastParent ? "    " : "│   ");
                }

                if (indent > 0)
                    sb.Append(isLast ? "└── " : "├── ");

                string expandIcon = isDirectory ? (expandedPaths.Contains(relPath) ? "[-] " : "[+] ") : "    ";
                string statusIcon = GetStatusIcon(status);
                string typeTag = isDirectory ? "<color=#FFCA28><b><D></b></color>" : "<color=#4FC3F7><F></color>";
                string displayName = (status == "!" || status == "D") ? $"<color=#FF4444>{name}</color>" : name;
                string sizeStr = (!isDirectory && !string.IsNullOrEmpty(sizeDisplay)) ? $" <color=#555555>({sizeDisplay})</color>" : "";

                sb.AppendLine($"{statusIcon} {expandIcon}{typeTag} {displayName}{sizeStr}");

                if (isDirectory && (expandedPaths.Contains(relPath) || string.IsNullOrEmpty(relPath) || foldersWithRelevantContent.Contains(relPath)))
                {
                    while (parentIsLast.Count <= indent)
                    {
                        parentIsLast.Add(false);
                    }
                    parentIsLast[indent] = isLast;

                    BuildTreeString(entry, rootDir, indent + 1, statusDict, sb, stats, expandedPaths, parentIsLast, showIgnored, foldersWithRelevantContent);
                }
            }
        }

        public static string GetStatusIcon(string status) => status switch
        {
            "M" => "<color=#FFD700><b>[M]</b></color>",
            "A" => "<color=#00FF41><b>[A]</b></color>",
            "I" => "<color=yellow>[I]</color>",
            "?" => "<color=#00E5FF><b>[?]</b></color>",
            "C" => "<color=#FF3D00><b>[C]</b></color>",
            "!" => "<color=#FF00FF><b>[!]</b></color>",
            _ => "<color=#444444>[ ]</color>"
        };

        private static string FormatBytes(long bytes)
        {
            string[] Suffix = { "B", "KB", "MB", "GB" };
            if (bytes == 0) return "0B";

            int i = 0;
            double dblSByte = bytes;
            while (dblSByte >= 1024 && i < Suffix.Length - 1)
            {
                dblSByte /= 1024.0;
                i++;
            }
            return $"{dblSByte:0.##}{Suffix[i]}";
        }

        public static async Task<HashSet<string>> GetProtectedPathsAsync(
    string workingDir, CancellationToken token = default)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(workingDir))
                return set;

            string xml = await RunAsync("propget svn:needs-lock -R --xml .", workingDir, token: token)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(xml))
                return set;

            string wd = workingDir.Replace('\\', '/').TrimEnd('/');

            try
            {
                var settings = new System.Xml.XmlReaderSettings
                {
                    DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                    XmlResolver = null
                };

                using var stringReader = new StringReader(xml);
                using var reader = System.Xml.XmlReader.Create(stringReader, settings);

                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();

                    if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.Name == "target")
                    {
                        string p = reader.GetAttribute("path");
                        if (string.IsNullOrWhiteSpace(p))
                            continue;

                        string norm = p.Replace('\\', '/');
                        if (wd.Length > 0 && norm.StartsWith(wd + "/", StringComparison.OrdinalIgnoreCase))
                            norm = norm.Substring(wd.Length + 1);

                        norm = norm.TrimStart('/');
                        if (!string.IsNullOrWhiteSpace(norm))
                            set.Add(norm);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogErrorToOutput("[SvnRunner] Protected-list parse error: " + ex.Message);
            }

            return set;
        }

        public static async Task<Dictionary<string, (string status, string size)>>
    GetFullStatusDictionaryAsync(
        string workingDir,
        bool includeIgnored = true,
        CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
            {
                throw new ArgumentException(
                    "Working directory cannot be null or empty.",
                    nameof(workingDir));
            }

            string cleanWorkingDir = Path.GetFullPath(workingDir.Trim());

            string output = await RunAsync(
                "status --no-ignore",
                cleanWorkingDir,
                token: token).ConfigureAwait(false);

            var statusDict =
                new Dictionary<string, (string status, string size)>(
                    StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(output))
                return statusDict;

            using var reader = new StringReader(output);

            string rawLine;

            while ((rawLine = reader.ReadLine()) != null)
            {
                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(rawLine) || rawLine.Length < 9)
                    continue;

                char contentStatus = rawLine[0];
                char propertyStatus = rawLine[1];
                char treeConflictStatus = rawLine.Length > 6
                    ? rawLine[6]
                    : ' ';

                string stat;

                if (contentStatus == 'C' ||
                    propertyStatus == 'C' ||
                    treeConflictStatus == 'C')
                {
                    stat = "C";
                }
                else if (contentStatus != ' ')
                {
                    stat = contentStatus.ToString();
                }
                else
                {
                    stat = propertyStatus.ToString();
                }

                bool isRelevant =
                    stat is "M" or "A" or "D" or "R" or "?" or "!" or "C" or "~" ||
                    (includeIgnored && stat == "I");

                if (!isRelevant)
                    continue;

                string pathPart = rawLine.Substring(8).TrimStart();
                if (string.IsNullOrWhiteSpace(pathPart))
                    continue;

                string rawPath = pathPart.Trim(
                    '\t',
                    ' ',
                    '\u00A0',
                    '\r',
                    '\n');

                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                string cleanPath = rawPath
                    .Replace('\\', '/')
                    .Trim('/');

                if (string.IsNullOrWhiteSpace(cleanPath))
                    continue;

                string size = string.Empty;

                if (stat is not ("D" or "!"))
                {
                    string fullPath = Path.Combine(cleanWorkingDir, rawPath);
                    try
                    {
                        if (File.Exists(fullPath))
                            size = GetFileSizeSafe(fullPath);
                    }
                    catch
                    {
                        size = string.Empty;
                    }
                }

                statusDict[cleanPath] = (stat, size);
            }

            if (!SVNLogBridge.IsShuttingDown)
            {
                SVNLogBridge.LogToOutput(
                    $"<color=green>[SVN]</color> Parser finished. Dictionary count: {statusDict.Count}");
            }

            return statusDict;
        }

        public static string GetFileSizeSafe(string fullPath)
        {
            if (Directory.Exists(fullPath) || !File.Exists(fullPath)) return "";

            try
            {
                FileInfo fi = new FileInfo(fullPath);
                return FormatBytes(fi.Length);
            }
            catch { return ""; }
        }

        public static async Task<string[]> GetRepoListAsync(string workingDir, string subFolder, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(subFolder))
                return Array.Empty<string>();

            string trimmedSub = subFolder.Trim();
            string targetUrl;

            if (trimmedSub.IndexOf("://", StringComparison.Ordinal) >= 0 || trimmedSub.StartsWith("^", StringComparison.Ordinal))
            {
                targetUrl = trimmedSub;
            }
            else
            {
                string repoUrl = await GetRepoUrlAsync(workingDir, token).ConfigureAwait(false);
                repoUrl = (repoUrl ?? string.Empty).TrimEnd('/');

                string projectRoot = repoUrl;

                int trunkIdx = repoUrl.IndexOf("/trunk/", StringComparison.OrdinalIgnoreCase);
                if (trunkIdx == -1 && repoUrl.EndsWith("/trunk", StringComparison.OrdinalIgnoreCase))
                    trunkIdx = repoUrl.IndexOf("/trunk", StringComparison.OrdinalIgnoreCase);

                int branchIdx = repoUrl.IndexOf("/branches/", StringComparison.OrdinalIgnoreCase);
                int tagIdx = repoUrl.IndexOf("/tags/", StringComparison.OrdinalIgnoreCase);

                if (trunkIdx != -1)
                    projectRoot = repoUrl.Substring(0, trunkIdx);
                else if (branchIdx != -1)
                    projectRoot = repoUrl.Substring(0, branchIdx);
                else if (tagIdx != -1)
                    projectRoot = repoUrl.Substring(0, tagIdx);
                else if (repoUrl.IndexOf('/') >= 0)
                    projectRoot = repoUrl.Substring(0, repoUrl.LastIndexOf('/'));

                targetUrl = $"{projectRoot}/{trimmedSub.TrimStart('/')}";
            }

            string output = await RunAsync(new List<string> { "ls", targetUrl }, workingDir, token: token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(output))
                return Array.Empty<string>();

            var lines = new List<string>();
            using var reader = new StringReader(output);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                string cleaned = line.Trim().TrimEnd('/');
                if (cleaned.Length > 0)
                    lines.Add(cleaned);
            }

            return lines.ToArray();
        }

        public static async Task<string> GetRepoUrlAsync(string workingDir, CancellationToken token = default)
        {
            string output = await RunAsync("info --xml", workingDir, true, token).ConfigureAwait(false);

            if (!string.IsNullOrEmpty(output))
            {
                try
                {
                    var settings = new System.Xml.XmlReaderSettings
                    {
                        DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                        XmlResolver = null
                    };

                    using var sr = new StringReader(output);
                    using var xr = System.Xml.XmlReader.Create(sr, settings);
                    var doc = XDocument.Load(xr, LoadOptions.None);
                    var urlElement = doc.Descendants("url").FirstOrDefault();
                    if (urlElement != null)
                        return urlElement.Value.Trim();
                }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogErrorToOutput($"[SVN] Failed to parse XML from svn info. Falling back. Error: {ex.Message}");
                }
            }

            const string errorMsg = "Failed to retrieve repository URL. Is this a valid SVN working copy?";
            if (!SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogError(errorMsg);
            throw new Exception(errorMsg);
        }

        public static string CleanSvnPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            var sb = new StringBuilder(path.Length);
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (!char.IsControl(c))
                    sb.Append(c == '\\' ? '/' : c);
            }

            string p = sb.ToString().Trim(' ', '"', '/');
            if (p.StartsWith("./", StringComparison.Ordinal))
                p = p.Substring(2);

            return p;
        }

        private static string NormalizeForLog(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Replace('\\', '/');
        }

        public static string SanitizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;

            var sb = new StringBuilder(path.Length);
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (!char.IsControl(c) && c != '\u00A0' && c != '\u200B')
                    sb.Append(c);
            }

            return sb.ToString().Trim();
        }

        public static string SanitizeSvnPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            var sb = new StringBuilder(path.Length);
            for (int i = 0; i < path.Length; i++)
            {
                char c = path[i];
                if (!char.IsControl(c) && c != '\u00A0')
                    sb.Append(c == '\\' ? '/' : c);
            }

            string cleaned = sb.ToString().Trim();
            if (cleaned.Length == 0)
                return string.Empty;

            bool looksLikeUrl = cleaned.IndexOf("://", StringComparison.Ordinal) > 0;
            if (!looksLikeUrl)
                return cleaned.TrimStart('/');

            string[] markers = { "/trunk/", "/branches/", "/tags/" };
            int cut = int.MaxValue;
            for (int i = 0; i < markers.Length; i++)
            {
                int idx = cleaned.IndexOf(markers[i], StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && idx < cut)
                    cut = idx;
            }

            if (cut != int.MaxValue)
                return cleaned.Substring(cut + 1);

            return cleaned.TrimStart('/');
        }

        #endregion

        #region Binary-safe execution (raw byte streaming)

        public static async Task<(int exitCode, string error)> RunToFileAsync(
            string command, string workingDir, string destFilePath, CancellationToken token = default)
        {
            return await RunToFileAsync(SplitArguments(command), workingDir, destFilePath, token).ConfigureAwait(false);
        }

        public static async Task<(int exitCode, string error)> RunToFileAsync(
    IEnumerable<string> args, string workingDir, string destFilePath, CancellationToken token = default)
        {
            // FIX: prawdziwa operacja ma pierwszenstwo przed rozgrzewka.
            CancelWarmUpProcess();

            if (string.IsNullOrWhiteSpace(destFilePath))
                throw new ArgumentException("Destination file path cannot be null or empty.", nameof(destFilePath));

            var argList = args.ToList();
            string safeArgs = BuildSafeArguments(argList);
            SVNLogBridge.LogToOutput($"[SVN QUEUE] Waiting (TOFILE): svn {safeArgs}");

            bool write = IsWriteCommand(argList);
            if (write) await _svnLock.EnterWriteAsync(token).ConfigureAwait(false);
            else await _svnLock.EnterReadAsync(token).ConfigureAwait(false);

            try
            {
                IncrementOperations();
                SVNLogBridge.LogToOutput($"[SVN QUEUE] Acquired (TOFILE): svn {safeArgs}");

                if (string.IsNullOrEmpty(workingDir)) throw new Exception("Working Directory is null!");

                var finalArgs = new List<string>(argList);
                if (!finalArgs.Contains("--non-interactive")) finalArgs.Add("--non-interactive");
                if (!finalArgs.Contains("--trust-server-cert")) finalArgs.Add("--trust-server-cert");

                var result = await ExecuteRawProcessToFileAsync(finalArgs, workingDir, destFilePath, token).ConfigureAwait(false);
                SVNLogBridge.LogToOutput($"[SvnRunner] TOFILE completed (code {result.exitCode}).");
                return result;
            }
            finally
            {
                try { if (write) _svnLock.ExitWrite(); else _svnLock.ExitRead(); }
                catch (Exception ex) { SVNLogBridge.LogErrorToOutput($"[SvnRunner] Lock release failed: {ex.Message}"); }
                DecrementOperations();
            }
        }

        private static void InvokeOnOperationError(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            var handlers = OnOperationError?.GetInvocationList();
            if (handlers == null) return;
            foreach (var h in handlers)
            {
                try { ((Action<string>)h).Invoke(message); }
                catch (Exception ex)
                {
                    if (!SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogErrorToOutput($"[SVN] OnOperationError handler error: {ex.Message}");
                }
            }
        }

        private static async Task<(int exitCode, string error)> ExecuteRawProcessToFileAsync(
    List<string> args, string workingDir, string destFilePath, CancellationToken token)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "svn",
                WorkingDirectory = Path.GetFullPath((workingDir ?? string.Empty).Trim()),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = BuildSafeArguments(args)
            };
            psi.EnvironmentVariables["SVN_SSH"] = BuildSshEnvironmentString(KeyPath);

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            SvnProcessTracker.Register(process);

            var stderrTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrSb = new StringBuilder();
            var stderrLock = new object();
            int stderrClosed = 0;

            DataReceivedEventHandler errorHandler = (s, e) =>
            {
                if (e.Data == null)
                {
                    if (Interlocked.Exchange(ref stderrClosed, 1) == 0)
                        stderrTcs.TrySetResult(true);
                    return;
                }

                if (IsSshBannerNoise(e.Data)) return;

                lock (stderrLock)
                {
                    stderrSb.AppendLine(e.Data);
                }
            };

            process.ErrorDataReceived += errorHandler;

            try
            {
                if (!process.Start())
                    throw new Exception("Failed to start SVN process.");

                process.BeginErrorReadLine();

                using var killOnCancel = token.Register(() =>
                {
                    try { SvnProcessTracker.Kill(process); } catch { }
                });

                string destDir = Path.GetDirectoryName(destFilePath);
                if (!string.IsNullOrEmpty(destDir))
                    Directory.CreateDirectory(destDir);

                using (var fs = new FileStream(destFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await process.StandardOutput.BaseStream.CopyToAsync(fs, 81920, token).ConfigureAwait(false);
                    await fs.FlushAsync(token).ConfigureAwait(false);
                }

                await WaitForExitAsync(process, token).ConfigureAwait(false);

                using var stderrTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stderrTimeout.Token);
                try
                {
                    await Task.WhenAny(stderrTcs.Task, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
                }
                catch { }

                string stderr;
                lock (stderrLock) stderr = stderrSb.ToString();

                return (process.ExitCode, stderr);
            }
            catch (OperationCanceledException)
            {
                try { SvnProcessTracker.Kill(process); } catch { }
                throw;
            }
            finally
            {
                process.ErrorDataReceived -= errorHandler;
                try { SvnProcessTracker.Unregister(process); } catch { }
            }
        }

        private static Action<string> CreateSynchronizedCallback(Action<string> callback)
        {
            if (callback == null)
                return null;

            SynchronizationContext context = SynchronizationContext.Current;
            int callerThreadId = Thread.CurrentThread.ManagedThreadId;

            return message =>
            {
                if (SVNLogBridge.IsShuttingDown)
                    return;

                if (context == null ||
                    Thread.CurrentThread.ManagedThreadId == callerThreadId)
                {
                    try { callback(message); } catch { }
                    return;
                }

                // Post, nie Send. Wątek pompy nie czeka na main thread.
                context.Post(_ =>
                {
                    if (SVNLogBridge.IsShuttingDown)
                        return;

                    try { callback(message); } catch { }
                }, null);
            };
        }

        public static void InvalidateInfoCache(string workingDir = null)
        {
            lock (_infoCacheLock)
            {
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    _infoCache.Clear();
                    return;
                }

                string cleanWd;
                try { cleanWd = Path.GetFullPath(workingDir.Trim()); }
                catch { cleanWd = workingDir.Trim(); }

                var keysToRemove = new List<string>();
                foreach (var key in _infoCache.Keys)
                {
                    if (string.Equals(key, cleanWd, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key.TrimEnd('\\', '/'), cleanWd.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                    {
                        keysToRemove.Add(key);
                    }
                }

                for (int i = 0; i < keysToRemove.Count; i++)
                    _infoCache.Remove(keysToRemove[i]);
            }
        }

        // Natychmiastowe, nieblokujące zamknięcie. Nie czeka na taski,
        // locki ani pompy stdout/stderr.
        public static void ShutdownNow()
        {
            if (Interlocked.Exchange(ref _shutdownNowDone, 1) == 1)
                return;

            // Najpierw zabij procesy svn/ssh. Pompy dostaną EOF
            // i same się zakończą.
            try { SvnProcessTracker.KillAll(); } catch { }

            lock (_infoCacheLock)
            {
                _infoCache.Clear();
            }

            bool notify = false;
            lock (_processingLock)
            {
                _activeOperationsCount = 0;
                if (_processingState)
                {
                    _processingState = false;
                    notify = true;
                }
            }

            // Event poza lockiem.
            if (notify)
            {
                try { InvokeProcessingStateChanged(false); } catch { }
            }
        }

        #endregion

#if UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        public static void ResetStaticState()
        {
            Interlocked.Exchange(ref _shutdownNowDone, 0);
            Interlocked.Exchange(ref _warmUpStarted, 0);

            try { _warmUpCts?.Cancel(); } catch { }
            _warmUpCts = null;

            lock (_infoCacheLock)
            {
                _infoCache.Clear();
            }

            lock (_processingLock)
            {
                _activeOperationsCount = 0;
                _processingState = false;
            }
        }
#endif
    }
}