using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace SVN.Core
{
    public class SVNFileProtection : SVNBase
    {
        private int _processingFlag;
        private const bool RunTransportDiagnostics = false;
        private const bool RequireLockToUnprotect = false;

        public SVNFileProtection(SVNUI svnUI, SVNManager svnManager) : base(svnUI, svnManager) { }

        private bool TryEnterProcessing()
        {
            if (Interlocked.Exchange(ref _processingFlag, 1) == 1) return false;
            IsProcessing = true;
            return true;
        }

        private void ExitProcessing()
        {
            IsProcessing = false;
            Interlocked.Exchange(ref _processingFlag, 0);
        }

        private static string EscapeForTMP(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0) return text;
            return text.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private static string NormRel(string s) =>
            (s ?? "").Replace((char)92, '/').TrimStart('/').TrimEnd('/');

        private static string QuoteArg(string value) =>
            $"\"{(value ?? "").Replace("\"", "\\\"")}\"";

        // ===================================================================
        //  KLASYFIKACJA BŁĘDÓW SVN
        // ===================================================================

        private enum PropFailKind { NotVersioned, DirectoryNode, NoProperty, Unknown }

        private static PropFailKind ClassifyPropError(string msg, bool isPropdel)
        {
            if (string.IsNullOrEmpty(msg)) return PropFailKind.Unknown;

            if (isPropdel &&
                (msg.Contains("nonexistent property", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("E200017", StringComparison.OrdinalIgnoreCase)))
                return PropFailKind.NoProperty;

            if (msg.Contains("not under version control", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("not a working copy", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("E155007", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("W155007", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("E155010", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("E200009", StringComparison.OrdinalIgnoreCase))
                return PropFailKind.NotVersioned;

            if (msg.Contains("is a directory", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("is already a directory", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("directory node", StringComparison.OrdinalIgnoreCase))
                return PropFailKind.DirectoryNode;

            return PropFailKind.Unknown;
        }

        // ===================================================================
        //  GUARD: czy SVN mówi o NASZYM pliku?
        // ===================================================================

        private static List<string> ExtractQuotedPaths(string msg)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(msg)) return result;
            int i = 0;
            while (i < msg.Length)
            {
                int s = msg.IndexOf((char)39, i);
                if (s < 0) break;
                int e = msg.IndexOf((char)39, s + 1);
                if (e < 0) break;
                string token = msg.Substring(s + 1, e - s - 1);
                if (token.IndexOf('/') >= 0 || token.IndexOf((char)92) >= 0) result.Add(token);
                i = e + 1;
            }
            return result;
        }

        private static bool PathsEqual(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(a.Replace((char)92, '/').Trim().TrimEnd('/'),
                                 b.Replace((char)92, '/').Trim().TrimEnd('/'),
                                 StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAncestorOrEqual(string maybeAncestor, string path)
        {
            if (string.IsNullOrWhiteSpace(maybeAncestor) || string.IsNullOrWhiteSpace(path)) return false;
            string a = maybeAncestor.Replace((char)92, '/').Trim().TrimEnd('/');
            string p = path.Replace((char)92, '/').Trim().TrimEnd('/');
            return string.Equals(a, p, StringComparison.OrdinalIgnoreCase) ||
                   p.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ErrorAddressesDifferentPath(string msg, string clean, string rel)
        {
            var quoted = ExtractQuotedPaths(msg);
            if (quoted.Count == 0) return false;
            foreach (var q in quoted)
            {
                if (PathsEqual(q, clean) || PathsEqual(q, rel)) return false;
                if (IsAncestorOrEqual(q, clean)) return false;
            }
            return true;
        }

        // ===================================================================
        //  DIAGNOSTYKA TRANSPORTU
        // ===================================================================

        private static async Task<(int exit, string stdout, string stderr)> RunDirectSvnAsync(
            string arguments, string workingDir, CancellationToken token = default)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "svn",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            if (!string.IsNullOrEmpty(workingDir)) psi.WorkingDirectory = workingDir;
            using var p = Process.Start(psi) ?? throw new Exception("Process.Start(svn) null.");

            Task<string> soTask = p.StandardOutput.ReadToEndAsync();
            Task<string> seTask = p.StandardError.ReadToEndAsync();

            // FIX: bez timeoutu. Proces konczy sie sam; kill tylko przy
            // anulowaniu tokenem przez callera.
            using var killOnCancel = token.Register(() =>
            {
                try { if (!p.HasExited) p.Kill(); } catch { }
            });

            await Task.Run(() => p.WaitForExit()).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            string so = await soTask.ConfigureAwait(false);
            string se = await seTask.ConfigureAwait(false);
            return (p.HasExited ? p.ExitCode : -1, so, se);
        }

        private async Task RunTransportDiagnosticsAsync(string clean, string root, CancellationToken token = default)
        {
            LogToLockPanel("<color=#FFA500><b>=== TRANSPORT DIAGNOSTICS ===</b></color>");
            try
            {
                string rel = MakeRelativePath(root, clean) ?? clean;
                var v = await RunDirectSvnAsync("--version", null, token).ConfigureAwait(false);
                LogToLockPanel($"  svn --version [DIRECT] : exit {v.exit}");
                var st = await SvnRunner.RunDetailedAsync($"status {QuoteArg(rel)}", root, false, false, token).ConfigureAwait(false);
                LogToLockPanel($"  [SvnRunner] status → exit {st.exitCode}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { LogToLockPanel($"  diagnostics error: {EscapeForTMP(ex.Message)}"); }
            LogToLockPanel("<color=#FFA500><b>=== END ===</b></color>");
        }

        // ===================================================================
        //  SNAPSHOT
        // ===================================================================

        public enum ProtectionState { Protected, PendingAdd, PendingRemoval }

        public sealed class ProtectionInfo
        {
            public string Path;
            public ProtectionState State;
            public string LockOwner;
            public bool LockIsMine;
        }

        public async Task<List<ProtectionInfo>> GetProtectionSnapshotAsync(CancellationToken token = default)
        {
            var result = new List<ProtectionInfo>();
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root)) return result;

            var activeRaw = await SvnRunner.GetProtectedPathsAsync(root, token).ConfigureAwait(false);
            var active = new HashSet<string>(
                activeRaw.Where(x => !string.IsNullOrWhiteSpace(x)).Select(NormRel),
                StringComparer.OrdinalIgnoreCase);

            var needsLockModified = await GetNeedsLockModifiedPathsAsync(root, active, token).ConfigureAwait(false);

            bool lockCacheReliable = await EnsureLockCacheFreshAsync(token).ConfigureAwait(false);
            if (!lockCacheReliable)
            {
                LogToLockPanel(
                    "<color=#FFA500>[Protection] Lock cache unreliable (server status failed). " +
                    "Lock ownership shown as unknown. Run 'Show Locks' to retry.</color>");
            }

            foreach (var p in active)
            {
                token.ThrowIfCancellationRequested();
                var info = new ProtectionInfo
                {
                    Path = p,
                    State = (needsLockModified != null && needsLockModified.Contains(p))
                        ? ProtectionState.PendingAdd
                        : ProtectionState.Protected
                };
                FillLockInfo(info);
                result.Add(info);
            }

            if (needsLockModified != null)
            {
                foreach (var p in needsLockModified)
                {
                    token.ThrowIfCancellationRequested();
                    if (active.Contains(p)) continue;

                    var info = new ProtectionInfo
                    {
                        Path = p,
                        State = ProtectionState.PendingRemoval
                    };
                    FillLockInfo(info);
                    result.Add(info);
                }
            }

            result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return result;
        }

        private static async Task<HashSet<string>> GetNeedsLockModifiedPathsAsync(
            string root, HashSet<string> workingNorm, CancellationToken token)
        {
            var modified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(root)) return modified;

            try
            {
                var st = await SvnRunner.RunDetailedAsync("status", root, false, false, token).ConfigureAwait(false);
                if (st.exitCode != 0) return null;

                var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in (st.output ?? "").Split((char)10))
                {
                    string line = raw.TrimEnd((char)13);
                    if (line.Length < 9) continue;
                    if (line[1] == 'M' || line[1] == 'C')
                    {
                        string p = SvnRunner.CleanSvnPath(line.Substring(8));
                        if (!string.IsNullOrWhiteSpace(p)) candidates.Add(NormRel(p));
                    }
                }
                if (candidates.Count == 0) return modified;

                var baseSet = await GetProtectedPathsAtRevisionAsync(root, "BASE", token).ConfigureAwait(false);
                if (baseSet == null) return null;

                foreach (var p in candidates)
                {
                    bool hasWorking = workingNorm.Contains(p);
                    bool hasBase = baseSet.Contains(p);
                    if (hasWorking != hasBase) modified.Add(p);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }

            return modified;
        }

        private static async Task<HashSet<string>> GetProtectedPathsAtRevisionAsync(
            string root, string revision, CancellationToken token)
        {
            try
            {
                var r = await SvnRunner.RunDetailedAsync(
                    $"propget -r {revision} -R --xml svn:needs-lock .", root, false, false, token).ConfigureAwait(false);
                if (r.exitCode != 0) return null;

                string xml = r.output ?? "";
                int start = xml.IndexOf('<');
                int end = xml.LastIndexOf('>');
                if (start < 0 || end <= start) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var doc = XDocument.Parse(xml.Substring(start, end - start + 1));
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in doc.Descendants("target"))
                {
                    string p = (string)t.Attribute("path");
                    if (string.IsNullOrEmpty(p)) continue;
                    string norm = NormRel(p);
                    if (norm.Length > 0) set.Add(norm);
                }
                return set;
            }
            catch (OperationCanceledException) { throw; }
            catch { return null; }
        }

        private void FillLockInfo(ProtectionInfo info)
        {
            info.LockOwner = null;
            info.LockIsMine = false;
            try
            {
                var locks = svnManager?.LockCache?.Locks;
                if (locks != null && locks.TryGetValue(info.Path, out var li))
                {
                    info.LockOwner = (li?.Owner ?? "").Trim();
                    string me = (svnManager?.CurrentUserName ?? "").Trim();
                    info.LockIsMine = !string.IsNullOrEmpty(info.LockOwner) &&
                        info.LockOwner.Equals(me, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { }
        }

        private async Task<bool> EnsureLockCacheFreshAsync(CancellationToken token = default)
        {
            var cache = svnManager?.LockCache;
            if (cache != null && cache.IsValid()) return true;

            var lockModule = svnManager?.GetModule<SVNLock>();
            if (lockModule == null)
                return cache != null && cache.IsValid();

            try
            {
                var result = await lockModule.RefreshLockCacheAsync(true, token).ConfigureAwait(false);
                return result.Succeeded;
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return false;
            }
        }

        // ===================================================================
        //  STATUS SCAN — --no-ignore, obsługa 'I' i '?'
        // ===================================================================

        private sealed class StatusScanResult
        {
            public bool Succeeded;
            public HashSet<string> Unversioned = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> IgnoredDirs = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> UnversionedDirs = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, char> ContentByPath = new(StringComparer.OrdinalIgnoreCase);

            public bool IsSafeToCommit(string rel)
            {
                if (Unversioned.Contains(rel)) return true;
                if (!ContentByPath.TryGetValue(rel, out var st)) return true;
                return st == ' ';
            }

            public bool IsUnderSkippedDir(string relNorm)
            {
                if (string.IsNullOrEmpty(relNorm)) return false;
                foreach (var dir in UnversionedDirs)
                {
                    if (string.Equals(relNorm, dir, StringComparison.OrdinalIgnoreCase) ||
                        relNorm.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                foreach (var dir in IgnoredDirs)
                {
                    if (string.Equals(relNorm, dir, StringComparison.OrdinalIgnoreCase) ||
                        relNorm.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }

        private static async Task<StatusScanResult> ScanStatusAsync(
            string root, string scopeRel, CancellationToken token)
        {
            var result = new StatusScanResult();
            if (string.IsNullOrWhiteSpace(root)) return result;

            string statusArg = string.IsNullOrEmpty(scopeRel) ? "." : QuoteArg(scopeRel);

            try
            {
                var st = await SvnRunner.RunDetailedAsync(
                    $"status --no-ignore {statusArg}", root, false, false, token).ConfigureAwait(false);

                if (st.exitCode != 0) return result;

                foreach (var raw in (st.output ?? "").Split((char)10))
                {
                    token.ThrowIfCancellationRequested();
                    string line = raw.TrimEnd((char)13);
                    if (line.Length < 9) continue;

                    char col0 = line[0];
                    string p = line.Substring(8).Trim();
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    p = NormRel(p);
                    if (p.Length == 0) continue;

                    if (col0 == '?')
                    {
                        result.Unversioned.Add(p);
                        string abs = Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(abs)) result.UnversionedDirs.Add(p);
                    }
                    else if (col0 == 'I')
                    {
                        string abs = Path.Combine(root, p.Replace('/', Path.DirectorySeparatorChar));
                        if (Directory.Exists(abs)) result.IgnoredDirs.Add(p);
                    }
                    else
                    {
                        result.ContentByPath[p] = col0;
                    }
                }
                result.Succeeded = true;
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            return result;
        }

        private static async Task<(Dictionary<string, char> map, bool reliable)> GetContentStatusForAsync(
            string root, List<string> relPaths, CancellationToken token = default)
        {
            var map = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(root) || relPaths == null || relPaths.Count == 0)
                return (map, true);

            var scan = await ScanStatusAsync(root, null, token).ConfigureAwait(false);
            if (!scan.Succeeded) return (map, false);

            foreach (var rel in relPaths)
            {
                string norm = NormRel(rel);
                if (string.IsNullOrEmpty(norm)) continue;
                if (scan.ContentByPath.TryGetValue(norm, out char c)) map[norm] = c;
            }
            return (map, true);
        }

        private static bool IsContentCleanForCommit(
            Dictionary<string, char> contentMap, bool reliable, string relNorm)
        {
            if (!reliable) return false;
            if (!contentMap.TryGetValue(relNorm, out char c)) return true;
            return c == ' ';
        }

        public async Task ProtectFiles(List<string> paths, CancellationToken token = default)
        {
            if (paths == null || paths.Count == 0) { LogToLockPanel("<color=#FFA500>[Protect] No files selected.</color>"); return; }
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root)) { LogToLockPanel("<color=#991B1B>[Protect] No working directory.</color>"); return; }
            if (!TryEnterProcessing()) return;

            LogToLockPanel($"<b><color=#1E90FF>[Protect]</color></b> Processing {paths.Count} item(s)...", append: false);

            var protectedFiles = new List<string>();
            var actuallyProcessed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int addedCount = 0, skippedDirs = 0, mismatchCount = 0, plumbingCount = 0, failed = 0;

            try
            {
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                if (RunTransportDiagnostics && paths.Count > 0)
                {
                    string firstClean = SvnRunner.ForceCleanPath(paths[0] ?? "");
                    if (File.Exists(firstClean)) await RunTransportDiagnosticsAsync(firstClean, root, token).ConfigureAwait(false);
                }

                foreach (var file in paths)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(file)) { failed++; continue; }
                    string clean = SvnRunner.ForceCleanPath(file);
                    if (string.IsNullOrWhiteSpace(clean)) { failed++; continue; }

                    if (Directory.Exists(clean)) { LogToLockPanel($"<color=#FFA500>Skipped (folder): {EscapeForTMP(clean)}</color>"); skippedDirs++; continue; }
                    if (!File.Exists(clean)) { LogToLockPanel($"<color=#FFA500>Skipped (not on disk): {EscapeForTMP(clean)}</color>"); failed++; continue; }

                    string rel = MakeRelativePath(root, clean);
                    if (string.IsNullOrWhiteSpace(rel)) { LogToLockPanel($"<color=#991B1B>Skipped (outside WC): {EscapeForTMP(clean)}</color>"); failed++; continue; }

                    bool wasAdded = false, ok = false, addSucceeded = false;

                    try
                    {
                        await SvnRunner.RunAsync($"propset svn:needs-lock \"\" {QuoteArg(clean)}", root, token: token).ConfigureAwait(false);
                        ok = true;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        string msg = ex.Message ?? "";
                        if (ErrorAddressesDifferentPath(msg, clean, rel))
                        { LogPlumbingBug(clean, rel, msg); plumbingCount++; }
                        else if (ClassifyPropError(msg, isPropdel: false) == PropFailKind.NotVersioned)
                        {
                            try
                            {
                                await SvnRunner.RunAsync($"add --parents {QuoteArg(clean)}", root, token: token).ConfigureAwait(false);
                                addSucceeded = true;
                                await SvnRunner.RunAsync($"propset svn:needs-lock \"\" {QuoteArg(clean)}", root, token: token).ConfigureAwait(false);
                                wasAdded = true; ok = true;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex2)
                            {
                                string msg2 = ex2.Message ?? "";
                                if (ErrorAddressesDifferentPath(msg2, clean, rel))
                                { LogPlumbingBug(clean, rel, msg2); plumbingCount++; }
                                else
                                {
                                    if (addSucceeded)
                                    { try { await SvnRunner.RunAsync($"revert {QuoteArg(clean)}", root).ConfigureAwait(false); } catch { } }
                                    LogToLockPanel($"<color=#991B1B>Failed (could not add): {EscapeForTMP(clean)}</color>\n<color=#FFFFFF>SVN: {EscapeForTMP(msg2)}</color>");
                                    failed++;
                                }
                            }
                        }
                        else if (ClassifyPropError(msg, isPropdel: false) == PropFailKind.DirectoryNode)
                        { LogMismatch(clean, msg); mismatchCount++; }
                        else
                        { LogToLockPanel($"<color=#991B1B>Failed: {EscapeForTMP(clean)}</color>\n<color=#FFFFFF>SVN: {EscapeForTMP(msg)}</color>"); failed++; }
                    }

                    if (ok)
                    {
                        protectedFiles.Add(clean);
                        actuallyProcessed[clean] = rel;
                        if (wasAdded) addedCount++;
                        LogToLockPanel(wasAdded
                            ? $"<color=#66FF66>Added + protected:</color> {EscapeForTMP(Path.GetFileName(clean))}"
                            : $"<color=#66FF66>Protected:</color> {EscapeForTMP(Path.GetFileName(clean))}");
                    }
                }

                if (protectedFiles.Count == 0)
                {
                    var s = new StringBuilder("<color=#991B1B>[Protect] Nothing protected.</color>");
                    if (mismatchCount > 0) s.Append($"\n<color=#991B1B>{mismatchCount} out of sync.</color>");
                    if (plumbingCount > 0) s.Append($"\n<color=#991B1B>{plumbingCount} wrong-path.</color>");
                    if (skippedDirs > 0) s.Append($"\n<color=#FFA500>{skippedDirs} folders skipped.</color>");
                    if (failed > 0) s.Append($"\n<color=#991B1B>{failed} failed.</color>");
                    LogToLockPanel(s.ToString());
                    return;
                }

                bool lockCacheReliable = await EnsureLockCacheFreshAsync(token).ConfigureAwait(false);
                string me = (svnManager?.CurrentUserName ?? "").Trim();

                var committable = new List<string>();
                var foreignLocked = new List<(string path, string owner)>();
                var contentModified = new List<string>();
                var skippedNoStatus = new List<string>();

                var protectionFileRels = protectedFiles
                    .Select(f => actuallyProcessed.TryGetValue(f, out var r) ? r : null)
                    .Where(r => !string.IsNullOrEmpty(r))
                    .ToList();

                var (contentMap, statusReliable) = await GetContentStatusForAsync(root, protectionFileRels, token).ConfigureAwait(false);

                if (!statusReliable)
                    LogToLockPanel("<color=#FFA500>[Protect] svn status failed after propset — auto-commit skipped.</color>");

                var locksDict = svnManager?.LockCache?.Locks;
                foreach (var clean in protectedFiles)
                {
                    string lockKeyNorm = NormRel(actuallyProcessed.TryGetValue(clean, out var rr) ? rr : "");

                    if (lockCacheReliable && !string.IsNullOrEmpty(lockKeyNorm) &&
                        locksDict != null && locksDict.TryGetValue(lockKeyNorm, out var li))
                    {
                        string owner = (li?.Owner ?? "").Trim();
                        if (!string.IsNullOrEmpty(owner) && !owner.Equals(me, StringComparison.OrdinalIgnoreCase))
                        { foreignLocked.Add((clean, owner)); continue; }
                    }

                    if (!statusReliable) { skippedNoStatus.Add(clean); continue; }

                    if (contentMap.TryGetValue(lockKeyNorm, out char cstat))
                    {
                        if (cstat == ' ' || cstat == 'A') committable.Add(clean);
                        else contentModified.Add(clean);
                    }
                    else committable.Add(clean);
                }

                if (contentModified.Count > 0)
                {
                    LogToLockPanel($"<color=#FFA500>[Protect] {contentModified.Count} skipped from commit (WIP):</color>");
                    foreach (var cm in contentModified)
                        LogToLockPanel($"<color=#FFA500>   - {EscapeForTMP(Path.GetFileName(cm))}</color>");
                }

                bool commitOk = true;
                if (committable.Count > 0)
                {
                    try { await RunWithTargetsAsync("commit -m \"[SVN] protect files (svn:needs-lock)\" --no-unlock", committable, root, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception cex)
                    {
                        commitOk = false;
                        LogToLockPanel($"<color=#991B1B>Commit FAILED: {EscapeForTMP(cex.Message)}</color>\n<color=#FFA500>→ PENDING ADD locally.</color>");
                    }
                }

                var summary = new StringBuilder();
                if (commitOk && committable.Count > 0) summary.Append($"<color=#66FF66>Published: {committable.Count}.</color>");
                else if (!commitOk) summary.Append($"<color=#FFA500>Saved locally: {committable.Count}.</color>");
                else summary.Append("<color=#FFA500>Nothing committed.</color>");
                if (addedCount > 0) summary.Append($"\n<color=#FFFFFF>{addedCount} new files added.</color>");
                if (contentModified.Count > 0) summary.Append($"\n<color=#FFA500>{contentModified.Count} saved locally (WIP).</color>");
                if (skippedNoStatus.Count > 0) summary.Append($"\n<color=#FFA500>{skippedNoStatus.Count} status unavailable (saved locally).</color>");
                if (!lockCacheReliable) summary.Append("\n<color=#FFA500>Lock ownership unverified during protect.</color>");
                if (foreignLocked.Count > 0)
                {
                    summary.Append($"\n<color=#8B0000>{foreignLocked.Count} NOT committed (foreign lock):</color>");
                    foreach (var fl in foreignLocked)
                        summary.Append($"\n<color=#8B0000>   - {EscapeForTMP(Path.GetFileName(fl.path))} ({EscapeForTMP(fl.owner)})</color>");
                }
                LogToLockPanel(summary.ToString());

                if (svnManager != null)
                {
                    svnManager.DiskChangesDetected = true;
                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { LogToLockPanel("<color=#FFA500>[Protect] Cancelled.</color>"); }
            catch (Exception ex) { LogToLockPanel($"<color=#991B1B>Protect Error:</color> {EscapeForTMP(ex.Message)}"); }
            finally { ExitProcessing(); }
        }

        public async Task ProtectInPathAsync(string scopeFolder = null, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace((scopeFolder ?? "").Trim()))
            { LogToLockPanel("<color=#FFAA00>[Protect] No scope. Nothing protected.</color>"); return; }

            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root)) return;
            if (!TryEnterProcessing()) return;

            LogToLockPanel($"<b><color=#1E90FF>[Protect]</color></b> Scope: {EscapeForTMP(scopeFolder)}", append: false);

            try
            {
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                string s = scopeFolder.Trim().Trim('"', (char)39).Replace((char)92, '/').Trim().TrimEnd('/');
                if (s == ".") s = "";
                if (!string.IsNullOrEmpty(s))
                {
                    string r = root.Replace((char)92, '/').TrimEnd('/');
                    if (s.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))
                        s = s.Substring(r.Length + 1);
                }

                string scopeAbs = Path.Combine(root, s.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(scopeAbs) && !File.Exists(scopeAbs))
                { LogToLockPanel($"<color=#FFAA00>[Protect] Path does not exist: {EscapeForTMP(s)}.</color>"); return; }

                bool lockCacheReliable = await EnsureLockCacheFreshAsync(token).ConfigureAwait(false);
                string me = (svnManager?.CurrentUserName ?? "").Trim();
                var alreadyProtected = await SvnRunner.GetProtectedPathsAsync(root, token).ConfigureAwait(false);

                var scan = await ScanStatusAsync(root, s, token).ConfigureAwait(false);
                if (!scan.Succeeded)
                {
                    LogToLockPanel(
                        "<color=#991B1B>[Protect] svn status FAILED — cannot determine versioning state.\n" +
                        "→ Aborted to protect your working copy. Run 'svn cleanup' and retry.</color>");
                    return;
                }

                var alreadyProtectedNorm = new HashSet<string>(
                    alreadyProtected.Where(x => !string.IsNullOrWhiteSpace(x)).Select(NormRel),
                    StringComparer.OrdinalIgnoreCase);

                var toProtect = new List<string>();
                var toAddAndProtect = new List<string>();
                int skippedForeignCount = 0, skippedAlreadyCount = 0, skippedSkippedDir = 0, skippedUnverifiedCount = 0;

                if (File.Exists(scopeAbs))
                    ProcessFileInto(scopeAbs, root, alreadyProtectedNorm, scan, me, lockCacheReliable,
                        toProtect, toAddAndProtect,
                        ref skippedForeignCount, ref skippedAlreadyCount, ref skippedSkippedDir,
                        ref skippedUnverifiedCount);
                else
                {
                    foreach (var f in Directory.EnumerateFiles(scopeAbs, "*", SearchOption.AllDirectories))
                    {
                        token.ThrowIfCancellationRequested();
                        if (f.Replace((char)92, '/').Contains("/.svn/") || f.EndsWith(".meta")) continue;
                        ProcessFileInto(f, root, alreadyProtectedNorm, scan, me, lockCacheReliable,
                            toProtect, toAddAndProtect,
                            ref skippedForeignCount, ref skippedAlreadyCount, ref skippedSkippedDir,
                            ref skippedUnverifiedCount);
                    }
                }

                if (skippedSkippedDir > 0)
                    LogToLockPanel($"<color=#00E5FF>[Protect]</color> Skipped {skippedSkippedDir} in unversioned/ignored dir.");

                if (toProtect.Count == 0 && toAddAndProtect.Count == 0)
                {
                    LogToLockPanel(
                        $"<color=yellow>[Protect] No files to protect (already: {skippedAlreadyCount}, " +
                        $"foreign: {skippedForeignCount}, unverified: {skippedUnverifiedCount}, " +
                        $"skipped: {skippedSkippedDir}).</color>");
                    return;
                }

                var successfullyProcessed = new List<string>();
                var relByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                int protectedCount = 0, addedCount = 0, failed = 0;

                foreach (var f in toProtect)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await SvnRunner.RunAsync($"propset svn:needs-lock \"\" {QuoteArg(f)}", root, token: token).ConfigureAwait(false);
                        protectedCount++;
                        successfullyProcessed.Add(f);
                        relByFile[f] = NormRel(MakeRelativePath(root, f));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { LogToLockPanel($"<color=#991B1B>Failed: {EscapeForTMP(Path.GetFileName(f))} — {EscapeForTMP(ex.Message)}</color>"); failed++; }
                }

                foreach (var f in toAddAndProtect)
                {
                    token.ThrowIfCancellationRequested();
                    bool addSucceeded = false;
                    try
                    {
                        await SvnRunner.RunAsync($"add --parents {QuoteArg(f)}", root, token: token).ConfigureAwait(false);
                        addSucceeded = true;
                        await SvnRunner.RunAsync($"propset svn:needs-lock \"\" {QuoteArg(f)}", root, token: token).ConfigureAwait(false);
                        addedCount++; protectedCount++;
                        successfullyProcessed.Add(f);
                        relByFile[f] = NormRel(MakeRelativePath(root, f));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        if (addSucceeded)
                        { try { await SvnRunner.RunAsync($"revert {QuoteArg(f)}", root).ConfigureAwait(false); } catch { } }
                        LogToLockPanel($"<color=#991B1B>Failed (add): {EscapeForTMP(Path.GetFileName(f))} — {EscapeForTMP(ex.Message)}</color>");
                        failed++;
                    }
                }

                var safeToCommit = new List<string>();
                int contentSkipped = 0;
                foreach (var f in successfullyProcessed)
                {
                    if (!File.Exists(f) && !Directory.Exists(f)) continue;
                    string rel = relByFile.TryGetValue(f, out var r) ? r : "";
                    if (string.IsNullOrEmpty(rel)) continue;

                    if (scan.IsSafeToCommit(rel)) safeToCommit.Add(f);
                    else
                    {
                        contentSkipped++;
                        LogToLockPanel($"<color=#FFA500>[Protect] Skipped (WIP): {EscapeForTMP(Path.GetFileName(f))} — local only.</color>");
                    }
                }

                if (safeToCommit.Count > 0)
                {
                    try { await RunWithTargetsAsync("commit -m \"[SVN] protect in path\" --no-unlock", safeToCommit, root, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception cex) { LogToLockPanel($"<color=#991B1B>Commit FAILED: {EscapeForTMP(cex.Message)}</color>"); }
                }

                var summary = new StringBuilder();
                summary.Append($"<color=green>Protected {protectedCount}.</color>");
                if (addedCount > 0) summary.Append($"\n<color=#00E5FF>{addedCount} new.</color>");
                if (contentSkipped > 0) summary.Append($"\n<color=#FFA500>{contentSkipped} local only (WIP).</color>");
                if (skippedAlreadyCount > 0) summary.Append($"\n<color=yellow>{skippedAlreadyCount} already.</color>");
                if (skippedForeignCount > 0) summary.Append($"\n<color=#991B1B>{skippedForeignCount} foreign lock.</color>");
                if (skippedUnverifiedCount > 0) summary.Append($"\n<color=#FFA500>{skippedUnverifiedCount} lock check unavailable.</color>");
                if (skippedSkippedDir > 0) summary.Append($"\n<color=#00E5FF>{skippedSkippedDir} under ignored/unversioned dir.</color>");
                if (failed > 0) summary.Append($"\n<color=#991B1B>{failed} failed.</color>");
                LogToLockPanel(summary.ToString());

                if (svnManager != null)
                {
                    svnManager.RaiseRepositoryStateChanged();
                    svnManager.DiskChangesDetected = true;
                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { LogToLockPanel("<color=#FFA500>[Protect] Cancelled.</color>"); }
            catch (Exception ex) { LogToLockPanel($"<color=#991B1B>Protect in path error:</color> {EscapeForTMP(ex.Message)}"); }
            finally { ExitProcessing(); }
        }

        private void ProcessFileInto(
    string filePath, string root, HashSet<string> alreadyProtectedNorm,
    StatusScanResult scan, string me, bool lockCacheReliable,
    List<string> toProtect, List<string> toAddAndProtect,
    ref int skippedForeign, ref int skippedAlready, ref int skippedSkippedDir,
    ref int skippedUnverified)
        {
            try
            {
                string clean = SvnRunner.ForceCleanPath(filePath);
                string rel = MakeRelativePath(root, clean);
                if (string.IsNullOrWhiteSpace(rel)) return;
                string relNorm = NormRel(rel);

                if (alreadyProtectedNorm.Contains(relNorm)) { skippedAlready++; return; }

                if (!lockCacheReliable)
                {
                    skippedUnverified++;
                    return;
                }

                var locks = svnManager?.LockCache?.Locks;
                if (locks != null && locks.TryGetValue(relNorm, out var li))
                {
                    string owner = (li?.Owner ?? "").Trim();
                    if (!string.IsNullOrEmpty(owner) && !owner.Equals(me, StringComparison.OrdinalIgnoreCase))
                    { skippedForeign++; return; }
                }

                if (scan.IsUnderSkippedDir(relNorm) && !scan.Unversioned.Contains(relNorm))
                { skippedSkippedDir++; return; }

                if (scan.Unversioned.Contains(relNorm)) toAddAndProtect.Add(clean);
                else toProtect.Add(clean);
            }
            catch { }
        }

        // ===================================================================
        //  UNPROTECT — fail-closed jeśli cache locków niewiarygodny
        // ===================================================================

        public async Task UnprotectFiles(List<string> paths, CancellationToken token = default)
        {
            if (paths == null || paths.Count == 0) { LogToLockPanel("<color=#FFA500>[Unprotect] No files.</color>"); return; }
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root)) { LogToLockPanel("<color=#991B1B>[Unprotect] No working directory.</color>"); return; }
            if (!TryEnterProcessing()) return;

            LogToLockPanel($"<b><color=#1E90FF>[Unprotect]</color></b> Processing {paths.Count} item(s)...", append: false);

            var propdelSucceeded = new List<string>();
            var pendingRemovalOnly = new List<string>();
            int skippedDirs = 0, mismatchCount = 0, plumbingCount = 0, notProtected = 0, failed = 0, lockRequiredCount = 0;
            var foreignBlocked = new List<(string path, string owner)>();

            try
            {
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                var activeSetRaw = await SvnRunner.GetProtectedPathsAsync(root, token).ConfigureAwait(false);
                var activeSet = new HashSet<string>(
                    activeSetRaw.Where(x => !string.IsNullOrWhiteSpace(x)).Select(NormRel),
                    StringComparer.OrdinalIgnoreCase);

                var needsLockModified = await GetNeedsLockModifiedPathsAsync(root, activeSet, token).ConfigureAwait(false);
                var pendingRemovalSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (needsLockModified != null)
                    foreach (var p in needsLockModified)
                        if (!activeSet.Contains(p)) pendingRemovalSet.Add(p);

                bool lockCacheReliable = await EnsureLockCacheFreshAsync(token).ConfigureAwait(false);
                if (!lockCacheReliable && !RequireLockToUnprotect)
                {
                    LogToLockPanel(
                        "<color=#991B1B>[Unprotect] ABORTED: cannot verify lock ownership " +
                        "(server status failed). Nothing changed.</color>\n" +
                        "<color=#FFFFFF>Run 'Show Locks' or 'svn cleanup' to restore lock data, then retry.</color>");
                    return;
                }

                string me = (svnManager?.CurrentUserName ?? "").Trim();
                var locksDict = svnManager?.LockCache?.Locks;

                foreach (var file in paths)
                {
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(file)) { failed++; continue; }
                    string clean = SvnRunner.ForceCleanPath(file);
                    if (string.IsNullOrWhiteSpace(clean)) { failed++; continue; }

                    if (Directory.Exists(clean)) { skippedDirs++; continue; }
                    if (!File.Exists(clean)) { failed++; continue; }

                    string rel = MakeRelativePath(root, clean);
                    if (string.IsNullOrWhiteSpace(rel)) { failed++; continue; }
                    string relNorm = NormRel(rel);
                    bool pendingRemoval = pendingRemovalSet.Contains(relNorm);

                    string lockOwner = null;
                    bool lockIsMine = false;
                    if (locksDict != null && locksDict.TryGetValue(relNorm, out var li))
                    {
                        lockOwner = (li?.Owner ?? "").Trim();
                        lockIsMine = !string.IsNullOrEmpty(lockOwner) && lockOwner.Equals(me, StringComparison.OrdinalIgnoreCase);
                    }

                    if (lockOwner != null && !lockIsMine)
                    {
                        LogToLockPanel($"<color=#8B0000>[BLOCKED] {EscapeForTMP(Path.GetFileName(clean))} — locked by {EscapeForTMP(lockOwner)}.</color>");
                        foreignBlocked.Add((clean, lockOwner));
                        continue;
                    }

                    if (lockOwner == null && RequireLockToUnprotect) { lockRequiredCount++; continue; }
                    if (lockOwner == null)
                        LogToLockPanel("<color=#FFA500>Warning: no lock held — removal will be published.</color>");

                    if (pendingRemoval) { pendingRemovalOnly.Add(clean); continue; }

                    try
                    {
                        await SvnRunner.RunAsync($"propdel svn:needs-lock {QuoteArg(clean)}", root, token: token).ConfigureAwait(false);
                        propdelSucceeded.Add(clean);
                        LogToLockPanel($"<color=#66FF66>Removed:</color> {EscapeForTMP(Path.GetFileName(clean))}");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        string msg = ex.Message ?? "";
                        if (ErrorAddressesDifferentPath(msg, clean, rel)) { LogPlumbingBug(clean, rel, msg); plumbingCount++; continue; }
                        switch (ClassifyPropError(msg, isPropdel: true))
                        {
                            case PropFailKind.NoProperty: notProtected++; break;
                            case PropFailKind.NotVersioned: notProtected++; break;
                            case PropFailKind.DirectoryNode: LogMismatch(clean, msg); mismatchCount++; break;
                            default:
                                LogToLockPanel($"<color=#991B1B>Failed: {EscapeForTMP(clean)}</color>\n<color=#FFFFFF>SVN: {EscapeForTMP(msg)}</color>");
                                failed++; break;
                        }
                    }
                }

                var candidates = new List<string>(propdelSucceeded.Count + pendingRemovalOnly.Count);
                candidates.AddRange(propdelSucceeded);
                candidates.AddRange(pendingRemovalOnly);

                if (candidates.Count == 0)
                {
                    var s = new StringBuilder("<color=#FFA500>[Unprotect] Nothing to commit.</color>");
                    if (foreignBlocked.Count > 0) s.Append($"\n<color=#8B0000>{foreignBlocked.Count} BLOCKED.</color>");
                    if (lockRequiredCount > 0) s.Append($"\n<color=#FFA500>{lockRequiredCount} lock required.</color>");
                    if (mismatchCount > 0) s.Append($"\n<color=#FFA500>{mismatchCount} out of sync.</color>");
                    if (plumbingCount > 0) s.Append($"\n<color=#991B1B>{plumbingCount} wrong-path.</color>");
                    if (notProtected > 0) s.Append($"\n<color=#FFA500>{notProtected} no protection.</color>");
                    if (skippedDirs > 0) s.Append($"\n<color=#FFA500>{skippedDirs} folders skipped.</color>");
                    if (failed > 0) s.Append($"\n<color=#991B1B>{failed} failed.</color>");
                    LogToLockPanel(s.ToString());
                    return;
                }

                var candidateRels = candidates
                    .Select(c => NormRel(MakeRelativePath(root, c)))
                    .Where(r => !string.IsNullOrEmpty(r))
                    .ToList();

                var (contentMap, statusReliable) = await GetContentStatusForAsync(root, candidateRels, token).ConfigureAwait(false);

                var committable = new List<string>();
                int contentSkipped = 0;

                if (!statusReliable)
                    LogToLockPanel("<color=#FFA500>[Unprotect] svn status failed — removal LOCAL only.</color>");
                else
                {
                    foreach (var clean in candidates)
                    {
                        string relNorm = NormRel(MakeRelativePath(root, clean));
                        if (IsContentCleanForCommit(contentMap, statusReliable, relNorm)) committable.Add(clean);
                        else
                        {
                            contentSkipped++;
                            LogToLockPanel($"<color=#FFA500>[Unprotect] Skipped (WIP): {EscapeForTMP(Path.GetFileName(clean))} — propdel local.</color>");
                        }
                    }
                }

                bool commitOk = true;
                if (committable.Count > 0)
                {
                    try { await RunWithTargetsAsync("commit -m \"[SVN] remove file protection\" --no-unlock", committable, root, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception cex) { commitOk = false; LogToLockPanel($"<color=#991B1B>Commit FAILED: {EscapeForTMP(cex.Message)}</color>"); }
                }

                var summary = new StringBuilder();
                if (commitOk && committable.Count > 0) summary.Append($"<color=#66FF66>Removal published: {committable.Count}.</color>");
                else if (!commitOk) summary.Append($"<color=#FFA500>Saved locally: {committable.Count}.</color>");
                else summary.Append("<color=#FFA500>Nothing committed.</color>");
                if (contentSkipped > 0) summary.Append($"\n<color=#FFA500>{contentSkipped} local only (WIP).</color>");
                if (foreignBlocked.Count > 0)
                {
                    summary.Append($"\n<color=#8B0000>{foreignBlocked.Count} BLOCKED:</color>");
                    foreach (var fb in foreignBlocked)
                        summary.Append($"\n<color=#8B0000>   - {EscapeForTMP(Path.GetFileName(fb.path))} ({EscapeForTMP(fb.owner)})</color>");
                }
                LogToLockPanel(summary.ToString());

                if (svnManager != null)
                {
                    svnManager.DiskChangesDetected = true;
                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { LogToLockPanel("<color=#FFA500>[Unprotect] Cancelled.</color>"); }
            catch (Exception ex) { LogToLockPanel($"<color=#991B1B>Unprotect Error:</color> {EscapeForTMP(ex.Message)}"); }
            finally { ExitProcessing(); }
        }

        // ===================================================================
        //  SHOW PROTECTED / UNPROTECT ALL
        // ===================================================================

        public async void ShowProtectedButton()
        {
            try { await ShowProtectedFiles().ConfigureAwait(false); }
            catch (Exception ex) { LogToLockPanel($"<color=#991B1B>Error:</color> {EscapeForTMP(ex.Message)}"); }
        }

        public async Task ShowProtectedFiles(CancellationToken token = default)
        {
            if (!TryEnterProcessing()) return;
            string root = svnManager?.WorkingDir;
            LogToLockPanel($"<b><color=#1E90FF>[Protected]</color></b> Scan: {EscapeForTMP(root)}", append: false);
            try
            {
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);
                var snapshot = await GetProtectionSnapshotAsync(token).ConfigureAwait(false);

                if (snapshot.Count == 0)
                { LogToLockPanel("<color=#FFFFFF>No protection states.</color>", append: false); return; }

                var committed = snapshot.Where(i => i.State == ProtectionState.Protected).ToList();
                var pendingAdds = snapshot.Where(i => i.State == ProtectionState.PendingAdd).ToList();
                var pendingRemovals = snapshot.Where(i => i.State == ProtectionState.PendingRemoval).ToList();

                var sb = new StringBuilder();
                sb.Append("<b><color=#1E90FF>=== PROTECTION STATUS ===</color></b>");

                if (committed.Count > 0)
                {
                    sb.Append($"\n\n<color=#66FF66><b>PROTECTED ({committed.Count}):</b></color>\n");
                    foreach (var i in committed)
                    {
                        if (i.LockIsMine) sb.Append($"  <color=#66FF66>[EDITABLE]</color> {EscapeForTMP(i.Path)}\n");
                        else if (i.LockOwner != null) sb.Append($"  <color=#991B1B>[READ-ONLY]</color> {EscapeForTMP(i.Path)} ← {EscapeForTMP(i.LockOwner)}\n");
                        else sb.Append($"  <color=#FFA500>[READ-ONLY]</color> {EscapeForTMP(i.Path)}\n");
                    }
                }
                if (pendingAdds.Count > 0)
                {
                    sb.Append($"\n<color=#FFFFFF><b>PENDING ADD ({pendingAdds.Count}):</b></color>\n");
                    foreach (var i in pendingAdds) sb.Append($"  [PENDING+] {EscapeForTMP(i.Path)}\n");
                }
                if (pendingRemovals.Count > 0)
                {
                    sb.Append($"\n<color=#FFA500><b>PENDING REMOVAL ({pendingRemovals.Count}):</b></color>\n");
                    foreach (var i in pendingRemovals)
                    {
                        sb.Append($"  [PENDING-] {EscapeForTMP(i.Path)}");
                        if (i.LockOwner != null && !i.LockIsMine) sb.Append($"  ← lock {EscapeForTMP(i.LockOwner)}");
                        sb.Append(((char)10).ToString());
                    }
                }
                LogToLockPanel(sb.ToString(), append: false);
            }
            catch (OperationCanceledException) { LogToLockPanel("<color=#FFA500>[Protected] Cancelled.</color>"); }
            catch (Exception ex) { LogToLockPanel($"<color=#991B1B>Error:</color> {EscapeForTMP(ex.Message)}"); }
            finally { ExitProcessing(); }
        }

        public async void UnprotectAllButton()
        {
            try
            {
                string root = svnManager?.WorkingDir;
                if (string.IsNullOrWhiteSpace(root)) return;

                List<ProtectionInfo> snapshot =
                    await GetProtectionSnapshotAsync().ConfigureAwait(false);
                if (snapshot.Count == 0) return;

                var targets = snapshot
                    .Select(i => Path.Combine(root, i.Path.Replace('/', Path.DirectorySeparatorChar)))
                    .ToList();
                await UnprotectFiles(targets).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogToLockPanel("<color=#FFA500>[Protected] Cancelled.</color>");
            }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=#991B1B>Error:</color> {EscapeForTMP(ex.Message)}");
            }
        }

        // ===================================================================
        //  REVERT — bezpiecznik (tylko needs-lock, nie całe node)
        // ===================================================================

        public async Task RevertProtectionChangeAsync(string fullPath, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return;
            string root = svnManager?.WorkingDir;
            if (string.IsNullOrWhiteSpace(root)) return;
            if (!TryEnterProcessing()) return;

            string cleanPath = SvnRunner.ForceCleanPath(fullPath);

            try
            {
                if (svnManager != null)
                    await svnManager.CancelBackgroundTasksAsync().ConfigureAwait(false);

                var st = await SvnRunner.RunDetailedAsync($"status {QuoteArg(cleanPath)}", root, false, false, token).ConfigureAwait(false);

                if (st.exitCode != 0)
                {
                    LogToLockPanel(
                        $"<color=#991B1B>Revert refused: svn status failed (exit {st.exitCode}).</color>\n" +
                        "<color=#FFFFFF>Cannot verify content state safely. Run 'svn cleanup' and retry.</color>");
                    return;
                }

                string raw = (st.output ?? "").Replace(((char)13).ToString(), "");
                int nl = raw.IndexOf((char)10);
                string line = nl >= 0 ? raw.Substring(0, nl) : raw;

                if (line.Length == 0)
                {
                    LogToLockPanel($"<color=#FFA500>Revert: no local changes for {EscapeForTMP(Path.GetFileName(cleanPath))} — nothing to do.</color>");
                    return;
                }

                char contentCol = line[0];

                if (contentCol == 'M' || contentCol == 'R' || contentCol == 'C' ||
                    contentCol == '!' || contentCol == '~' || contentCol == 'D')
                {
                    LogToLockPanel(
                        $"<color=#991B1B>Revert refused: {EscapeForTMP(Path.GetFileName(cleanPath))} has uncommitted CONTENT changes (status '{contentCol}').</color>\n" +
                        "<color=#FFFFFF>Commit the content first, or use your SVN client to revert manually.</color>");
                    return;
                }

                if (contentCol == 'A')
                {
                    await SvnRunner.RunAsync($"revert {QuoteArg(cleanPath)}", root, token: token).ConfigureAwait(false);
                    LogToLockPanel($"<color=green>Protection cancelled (file kept on disk):</color> {EscapeForTMP(Path.GetFileName(cleanPath))}");
                }
                else if (contentCol == ' ')
                {
                    var working = await SvnRunner.RunDetailedAsync(
                        $"propget svn:needs-lock {QuoteArg(cleanPath)}", root, false, false, token).ConfigureAwait(false);
                    var baseVal = await SvnRunner.RunDetailedAsync(
                        $"propget -r BASE svn:needs-lock {QuoteArg(cleanPath)}", root, false, false, token).ConfigureAwait(false);

                    bool hasWorking = working.exitCode == 0;
                    bool hasBase = baseVal.exitCode == 0;

                    string workingValue = (working.output ?? "").Replace(((char)13).ToString(), "").TrimEnd((char)10);
                    string baseValue = (baseVal.output ?? "").Replace(((char)13).ToString(), "").TrimEnd((char)10);

                    if (hasWorking && !hasBase)
                    {
                        await SvnRunner.RunAsync($"propdel svn:needs-lock {QuoteArg(cleanPath)}", root, token: token).ConfigureAwait(false);
                        LogToLockPanel($"<color=green>Protection cancelled (propdel):</color> {EscapeForTMP(Path.GetFileName(cleanPath))}");
                    }
                    else if (!hasWorking && hasBase)
                    {
                        string propArg = baseValue.Length == 0 ? "\"\"" : QuoteArg(baseValue);
                        await SvnRunner.RunAsync($"propset svn:needs-lock {propArg} {QuoteArg(cleanPath)}", root, token: token).ConfigureAwait(false);
                        LogToLockPanel($"<color=green>Protection restored (propset from BASE):</color> {EscapeForTMP(Path.GetFileName(cleanPath))}");
                    }
                    else if (hasWorking && hasBase)
                    {
                        if (workingValue != baseValue)
                        {
                            string propArg = baseValue.Length == 0 ? "\"\"" : QuoteArg(baseValue);
                            await SvnRunner.RunAsync($"propset svn:needs-lock {propArg} {QuoteArg(cleanPath)}", root, token: token).ConfigureAwait(false);
                            LogToLockPanel($"<color=green>Protection value restored:</color> {EscapeForTMP(Path.GetFileName(cleanPath))}");
                        }
                        else
                        {
                            LogToLockPanel("<color=#FFA500>needs-lock unchanged — nothing to revert.</color>");
                        }
                    }
                    else
                    {
                        LogToLockPanel($"<color=#FFA500>No needs-lock to revert for {EscapeForTMP(Path.GetFileName(cleanPath))}.</color>");
                    }
                }
                else
                {
                    LogToLockPanel($"<color=#991B1B>Revert refused: unexpected status '{contentCol}'.</color>");
                    return;
                }

                if (svnManager != null)
                {
                    svnManager.DiskChangesDetected = true;
                    var statusModule = svnManager.GetModule<SVNStatus>();
                    if (statusModule != null)
                        await statusModule.RefreshAfterAction().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { LogToLockPanel("<color=#FFA500>[Revert] Cancelled.</color>"); }
            catch (Exception ex)
            {
                LogToLockPanel($"<color=#991B1B>Revert error:</color> {EscapeForTMP(Path.GetFileName(cleanPath))} — {EscapeForTMP(ex.Message)}");
            }
            finally { ExitProcessing(); }
        }

        // ===================================================================
        //  Pomocnicze
        // ===================================================================

        private void LogMismatch(string clean, string svnMsg)
        {
            LogToLockPanel(
                $"<color=#991B1B>Mismatch (SVN reports directory): {EscapeForTMP(clean)}</color>\n" +
                $"<color=#FFFFFF>SVN: {EscapeForTMP(svnMsg)}</color>\n" +
                "<color=#991B1B>→ Run Update / 'svn cleanup'.</color>");
        }

        private void LogPlumbingBug(string clean, string rel, string msg)
        {
            var reported = ExtractQuotedPaths(msg);
            string reportedStr = reported.Count > 0 ? string.Join("  |  ", reported.Select(EscapeForTMP)) : "(no path in message)";
            LogToLockPanel(
                $"<color=#991B1B>[PLUMBING] SVN addressed a DIFFERENT path!</color>\n" +
                $"   requested : {EscapeForTMP(clean)}\n" +
                $"   SVN says  : {reportedStr}");
        }

        private static string MakeRelativePath(string root, string fullPath)
        {
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(fullPath)) return null;
            string r = root.Replace((char)92, '/').TrimEnd('/');
            string f = fullPath.Replace((char)92, '/').TrimEnd('/');
            if (string.Equals(f, r, StringComparison.OrdinalIgnoreCase)) return ".";
            if (f.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase)) return f.Substring(r.Length + 1);
            return null;
        }

        private static async Task RunWithTargetsAsync(string command, List<string> files, string root, CancellationToken token = default)
        {
            string targetsFile = Path.Combine(Path.GetTempPath(), $"svn_prot_{Guid.NewGuid():N}.txt");
            await File.WriteAllLinesAsync(targetsFile, files, new UTF8Encoding(false), token).ConfigureAwait(false);
            try { await SvnRunner.RunAsync($"{command} --targets {QuoteArg(targetsFile)}", root, token: token).ConfigureAwait(false); }
            finally { try { if (File.Exists(targetsFile)) File.Delete(targetsFile); } catch { } }
        }

        private void LogToLockPanel(string message, bool append = true)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (SVNLogBridge.IsShuttingDown) return;
                if (svnUI?.LockDisplayArea != null)
                    SVNLogBridge.UpdateUIField(svnUI.LockDisplayArea, message, append: append);
                else
                    SVNLogBridge.LogLine(message, append);
            });
        }
    }
}
