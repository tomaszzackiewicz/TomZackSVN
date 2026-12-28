using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    public static class SVNShared
    {
        private static readonly string[] SvnUrlPrefixes =
        {
            "http://", "https://", "svn://", "svn+ssh://", "file://"
        };

        public static bool IsServerPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;

            string trimmed = path.Trim();
            if (trimmed.Length == 0) return false;
            if (trimmed[0] == '/') return true;

            for (int i = 0; i < SvnUrlPrefixes.Length; i++)
            {
                if (trimmed.StartsWith(SvnUrlPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static bool TryGetRelativePath(string root, string input, out string safeRelative)
        {
            safeRelative = null;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(input))
                return false;

            try
            {
                string fullRoot = NormalizeDirectoryPath(Path.GetFullPath(root.Trim()));
                if (fullRoot.Length == 0)
                    return false;

                string combined = Path.IsPathRooted(input.Trim())
                    ? input.Trim()
                    : Path.Combine(fullRoot, input.Trim());

                string fullInput = NormalizeDirectoryPath(Path.GetFullPath(combined));
                if (fullInput.Length == 0)
                    return false;

                if (fullInput.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    safeRelative = string.Empty;
                    return true;
                }

                string prefix = fullRoot.EndsWith("/", StringComparison.Ordinal)
                    ? fullRoot
                    : fullRoot + "/";

                if (fullInput.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    safeRelative = fullInput.Substring(prefix.Length);
                    return true;
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public static string EscapeSvnArg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return arg;
            return arg.Replace('\\', '/').Replace("\"", "\\\"");
        }

        public static bool TryStartProcess(ProcessStartInfo psi, Action<Exception> onError = null)
        {
            if (psi == null) return false;

            try
            {
                using Process process = Process.Start(psi);
                return process != null;
            }
            catch (Exception ex)
            {
                InvokeErrorCallback(onError, ex);
                return false;
            }
        }

        public static Process TryStartProcessTracked(ProcessStartInfo psi, Action<Exception> onError = null)
        {
            if (psi == null) return null;

            try
            {
                Process process = Process.Start(psi);
                if (process != null)
                    SvnProcessTracker.Register(process);
                return process;
            }
            catch (Exception ex)
            {
                InvokeErrorCallback(onError, ex);
                return null;
            }
        }

        public static void CancelAndDisposeLater(CancellationTokenSource cts)
        {
            if (cts == null) return;

            try
            {
                if (!cts.IsCancellationRequested)
                    cts.Cancel();
            }
            catch { }

            if (SVNLogBridge.IsShuttingDown)
            {
                try { cts.Dispose(); } catch { }
                return;
            }

            _ = DisposeAfterDelayAsync(cts);
        }

        private static async Task DisposeAfterDelayAsync(CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(1000).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                try { cts.Dispose(); } catch { }
            }
        }

        public static void CleanupOldFiles(string folder, string searchPattern, TimeSpan maxAge)
        {
            if (string.IsNullOrWhiteSpace(folder) || maxAge <= TimeSpan.Zero)
                return;

            string pattern = string.IsNullOrWhiteSpace(searchPattern) ? "*" : searchPattern;

            try
            {
                if (!Directory.Exists(folder)) return;

                DateTime threshold = DateTime.UtcNow - maxAge;
                foreach (string file in Directory.EnumerateFiles(folder, pattern))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < threshold)
                        {
                            FileAttributes attrs = File.GetAttributes(file);
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);

                            File.Delete(file);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static string NormalizeDirectoryPath(string path)
        {
            string normalized = path.Replace('\\', '/');
            while (normalized.Contains("//"))
                normalized = normalized.Replace("//", "/");

            if (normalized.Length > 1)
                normalized = normalized.TrimEnd('/');

            return normalized;
        }

        private static void InvokeErrorCallback(Action<Exception> onError, Exception ex)
        {
            if (onError == null || SVNLogBridge.IsShuttingDown) return;
            try { onError(ex); } catch { }
        }
    }
}
