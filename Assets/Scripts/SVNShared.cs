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
            if (path[0] == '/') return true;
            foreach (string prefix in SvnUrlPrefixes)
            {
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public static bool TryGetRelativePath(string root, string input, out string safeRelative)
        {
            safeRelative = null;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(input)) return false;
            try
            {
                string fullRoot = Path.GetFullPath(root).Replace('\\', '/').TrimEnd('/');
                string fullInput = Path.GetFullPath(Path.Combine(fullRoot, input)).Replace('\\', '/');

                if (fullInput.Equals(fullRoot, StringComparison.OrdinalIgnoreCase))
                {
                    safeRelative = "";
                    return true;
                }

                if (fullInput.StartsWith(fullRoot + "/", StringComparison.OrdinalIgnoreCase))
                {
                    safeRelative = fullInput.Substring(fullRoot.Length + 1);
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
            try
            {
                using var process = Process.Start(psi);
                return process != null;
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                return false;
            }
        }

        public static Process TryStartProcessTracked(ProcessStartInfo psi, Action<Exception> onError = null)
        {
            try
            {
                return Process.Start(psi);
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                return null;
            }
        }

        public static void CancelAndDisposeLater(CancellationTokenSource cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); } catch { }
            _ = Task.Delay(1000).ContinueWith(_ => { try { cts.Dispose(); } catch { } });
        }

        public static void CleanupOldFiles(string folder, string searchPattern, TimeSpan maxAge)
        {
            try
            {
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
                DateTime threshold = DateTime.UtcNow - maxAge;
                foreach (string file in Directory.EnumerateFiles(folder, searchPattern))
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
    }
}