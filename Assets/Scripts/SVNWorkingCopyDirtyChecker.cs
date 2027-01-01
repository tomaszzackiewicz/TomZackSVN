using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SVN.Core
{
    public static class SVNWorkingCopyDirtyChecker
    {
        public static async Task<WorkingCopyDirtyState> GetDirtyStateAsync(string path, CancellationToken token = default)
        {
            var state = new WorkingCopyDirtyState();
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                state.HasVersionedChanges = true;
                return state;
            }

            try
            {
                string output = await SvnRunner.RunAsync("status", path, token: token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(output)) return state;

                using var reader = new StringReader(output);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    char col0 = line[0];
                    char col1 = line.Length > 1 ? line[1] : ' ';
                    char col6 = line.Length > 6 ? line[6] : ' ';

                    if (col0 == '?') state.UnversionedCount++;
                    else if (col0 != ' ' && col0 != 'I' && col0 != 'X')
                        state.HasVersionedChanges = true;

                    if (col1 != ' ')
                        state.HasVersionedChanges = true;

                    if (col0 == 'C' || col1 == 'C' || col6 == 'C')
                        state.ConflictedCount++;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                if (!SVNLogBridge.IsShuttingDown)
                {
                    try { SVNLogBridge.LogErrorToOutput($"[SVN] Dirty-state check failed: {ex.Message}"); }
                    catch { }
                }
                state.HasVersionedChanges = true;
            }

            return state;
        }

        public static async Task<bool> HasLocalModificationsAsync(string workingDir, bool includeUnversioned,
            CancellationToken token = default)
        {
            var state = await GetDirtyStateAsync(workingDir, token).ConfigureAwait(false);
            return includeUnversioned ? state.IsDirty : state.IsBlockingDirty;
        }
    }
}