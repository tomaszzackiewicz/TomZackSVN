using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    public class SVNMissing : SVNBase, IDisposable
    {
        private CancellationTokenSource _cts;
        private readonly SemaphoreSlim _operationLock = new SemaphoreSlim(1, 1);
        private const int BatchSize = 500;
        private int _processingFlag;
        private int _ownsProcessing;
        private int _disposed;
        private int _activeOperations;

        private float _lastFixMissingClickTime = -10f;

        public SVNMissing(SVNUI ui, SVNManager manager) : base(ui, manager)
        {
            if (!SVNLogBridge.IsShuttingDown)
                UnityMainThreadDispatcher.EnsureExists();
        }

        private void LogToConsole(string msg, bool append = true)
        {
            if (SVNLogBridge.IsShuttingDown || string.IsNullOrWhiteSpace(msg)) return;
            PostToMainThread(() =>
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine(msg, append);
            });
        }

        public void Cancel()
        {
            try
            {
                var cts = Volatile.Read(ref _cts);
                if (cts == null || cts.IsCancellationRequested) return;
                cts.Cancel();
                LogToConsole("<color=#8B0000><b>[Missing Files]</b> Cancel requested...</color>");
            }
            catch (ObjectDisposedException) { }
        }

        public async void FixMissingFiles()
        {
            if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown) return;

            float clickTime = Time.unscaledTime;
            if (!ConfirmFixMissing(clickTime))
                return;

            if (Interlocked.Exchange(ref _processingFlag, 1) == 1)
            {
                LogToConsole("<color=#FFAA00><b>[Missing Files]</b> Another operation is already in progress.</color>");
                return;
            }

            Interlocked.Increment(ref _activeOperations);
            bool hasLock = false;
            CancellationTokenSource localCts = null;

            try
            {
                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown)
                    return;

                try
                {
                    hasLock = await _operationLock.WaitAsync(0).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (!hasLock)
                {
                    LogToConsole("<color=#FFAA00><b>[Missing Files]</b> Another operation is already in progress.</color>");
                    return;
                }

                if (Volatile.Read(ref _disposed) == 1 || SVNLogBridge.IsShuttingDown)
                    return;

                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                {
                    LogToConsole("<color=#FFAA00>Error:</color> Working directory does not exist.");
                    return;
                }

                Interlocked.Exchange(ref _ownsProcessing, 1);
                IsProcessing = true;

                localCts = new CancellationTokenSource();
                var previousCts = Interlocked.Exchange(ref _cts, localCts);
                if (previousCts != null && !ReferenceEquals(previousCts, localCts))
                    SVNShared.CancelAndDisposeLater(previousCts);

                var token = localCts.Token;

                LogToConsole("<b>[Missing Files]</b> Scanning for items removed from disk...");

                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                int removedCount = await FixMissingLogicAsync(token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                await Task.Delay(250, token).ConfigureAwait(false);

                var statusModule = svnManager?.GetModule<SVNStatus>();
                if (statusModule != null)
                {
                    LogToConsole("<color=#4FC3F7>Refreshing SVN status...</color>");
                    await statusModule.ExecuteRefreshWithAutoExpand(force: true).ConfigureAwait(false);
                }

                if (removedCount > 0)
                    LogToConsole($"<color=green><b>SUCCESS!</b></color> Removed {removedCount} missing file(s) from SVN index.");
                else
                    LogToConsole("<color=yellow>No missing files found.</color>");
            }
            catch (OperationCanceledException)
            {
                LogToConsole("<color=#8B0000>Fix missing files cancelled.</color>");
            }
            catch (Exception ex)
            {
                string safeMsg = EscapeForTMP(ex.Message);
                string safeFull = EscapeForTMP(ex.ToString());
                PostToMainThread(() =>
                {
                    if (SVNLogBridge.IsShuttingDown) return;
                    SVNLogBridge.LogToOutput($"<color=#FFAA00>FixMissing Error:</color> {safeMsg}");
                    SVNLogBridge.LogErrorToOutput($"[SVN] FixMissing: {safeFull}");
                });
            }
            finally
            {
                if (Interlocked.Exchange(ref _ownsProcessing, 0) == 1)
                    IsProcessing = false;

                if (localCts != null)
                {
                    Interlocked.CompareExchange(ref _cts, null, localCts);
                    SVNShared.CancelAndDisposeLater(localCts);
                }

                if (hasLock)
                {
                    try { _operationLock.Release(); }
                    catch (SemaphoreFullException) { }
                    catch (ObjectDisposedException) { }
                }

                Interlocked.Exchange(ref _processingFlag, 0);

                if (Interlocked.Decrement(ref _activeOperations) == 0 && Volatile.Read(ref _disposed) == 1)
                {
                    try { _operationLock.Dispose(); } catch { }
                }
            }
        }

        private bool ConfirmFixMissing(float currentTime)
        {
            if (!UnityMainThreadDispatcher.IsMainThread)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    SVNLogBridge.LogWarning(
                        "[SVN Missing] Confirmation must be triggered from UI (main thread). Operation denied.");
                }
                return false;
            }

            const float ConfirmationWindow = 5f;
            const float MinDoubleClickDelay = 0.30f;

            float elapsed = currentTime - _lastFixMissingClickTime;

            if (elapsed > ConfirmationWindow || _lastFixMissingClickTime < 0f)
            {
                _lastFixMissingClickTime = currentTime;
                LogToConsole(
                    "<color=#FFAA00><b>[Missing Files]</b></color> This will permanently remove missing items from the SVN index!\n" +
                    "Press the button again within <b>5 seconds</b> to confirm.");
                return false;
            }

            if (elapsed < MinDoubleClickDelay)
            {
                _lastFixMissingClickTime = currentTime;
                LogToConsole("<color=#FFAA00><b>[Missing Files]</b></color> Confirmation too fast — press once again.");
                return false;
            }

            _lastFixMissingClickTime = -10f;
            return true;
        }

        public async Task<int> FixMissingLogicAsync(CancellationToken token = default)
        {
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root))
                return 0;

            var statusDict = await SvnRunner.GetFullStatusDictionaryAsync(root, false, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            var missingFiles = statusDict
                .Where(x => x.Value.status.StartsWith("!", StringComparison.Ordinal))
                .Select(x => x.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (missingFiles.Count == 0)
                return 0;

            var cleanMissingFiles = missingFiles
                .Select(p => SvnRunner.SanitizeSvnPath(p.Trim().Replace('\\', '/')))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            var sortedMissing = cleanMissingFiles.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();

            var filteredMissing = new List<string>(sortedMissing.Count);
            foreach (var path in sortedMissing)
            {
                bool isNested = filteredMissing.Any(parent => path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase));
                if (!isNested)
                {
                    filteredMissing.Add(path);
                }
            }

            int skippedNested = cleanMissingFiles.Count - filteredMissing.Count;
            LogToConsole($"Found <b>{cleanMissingFiles.Count}</b> missing items." + (skippedNested > 0 ? $" <color=yellow>(Optimized: skipped {skippedNested} nested files to prevent errors)</color>" : ""));
            LogToConsole("Removing from SVN index...");

            int total = filteredMissing.Count;
            int processed = 0;
            int failed = 0;

            for (int i = 0; i < total; i += BatchSize)
            {
                token.ThrowIfCancellationRequested();
                var batch = filteredMissing
                    .Skip(i)
                    .Take(BatchSize)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToList();

                if (batch.Count == 0)
                    continue;

                string tempFile = Path.Combine(Path.GetTempPath(), $"svn_missing_{Guid.NewGuid():N}.txt");

                try
                {
                    await Task.Run(() => File.WriteAllLines(tempFile, batch, new UTF8Encoding(false)), token).ConfigureAwait(false);
                    await SvnRunner.RunAsync($"delete --force --targets \"{tempFile}\"", root, false, token).ConfigureAwait(false);
                    processed += batch.Count;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogToConsole($"<color=yellow>Batch failed ({EscapeForTMP(ex.Message)}). Retrying files individually...</color>");

                    foreach (var singleFile in batch)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            await SvnRunner.RunAsync($"delete --force \"{SVNShared.EscapeSvnArg(singleFile)}\"", root, false, token).ConfigureAwait(false);
                            processed++;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception singleEx)
                        {
                            if (IsAlreadyRemovedError(singleEx.Message))
                            {
                                processed++;
                                continue;
                            }

                            failed++;
                            LogToConsole($"<color=#FFAA00>Failed to remove:</color> {EscapeForTMP(singleFile)} - {EscapeForTMP(singleEx.Message)}");
                        }
                    }
                }
                finally
                {
                    if (File.Exists(tempFile))
                    {
                        try { File.Delete(tempFile); } catch { }
                    }
                }

                LogToConsole($"  Progress: {processed}/{total} files removed.", true);
            }

            if (failed > 0)
                LogToConsole($"<color=#FFAA00>Warning:</color> {failed} file(s) could not be removed due to errors.");

            return processed;
        }

        private static bool IsAlreadyRemovedError(string message)
        {
            if (string.IsNullOrEmpty(message)) return false;

            return message.IndexOf("is not under version control", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("E200009", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   message.IndexOf("W155010", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            var localCts = Interlocked.Exchange(ref _cts, null);
            if (localCts != null)
                SVNShared.CancelAndDisposeLater(localCts);

            if (Volatile.Read(ref _activeOperations) == 0)
            {
                try { _operationLock.Dispose(); } catch { }
            }

            GC.SuppressFinalize(this);
        }
    }
}
