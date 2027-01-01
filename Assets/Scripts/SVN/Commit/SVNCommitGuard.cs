using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public sealed class SVNCommitGuard
    {
        private readonly SVNManager _manager;
        private readonly SVNCommitUi _ui;

        private static readonly TimeSpan LockVerificationTimeout =
            TimeSpan.FromSeconds(30);

        private static readonly TimeSpan ProtectedPathsTimeout =
            TimeSpan.FromSeconds(30);

        public SVNCommitGuard(SVNManager manager, SVNCommitUi ui)
        {
            _manager = manager;
            _ui = ui;
        }

        #region Report Logging

        public void LogReport(string operationName, SVNPreCommitGuardReport report)
        {
            if (report == null || _ui == null)
                return;

            string safeOperation = string.IsNullOrWhiteSpace(operationName)
                ? "Commit"
                : operationName.Trim();

            var hardBlockers = ToListSafe(report.HardBlockers);
            var warnings = ToListSafe(report.Warnings);
            var lockedTargets = ToListSafe(report.LockedByOtherTargets);
            var lockedByMeDeletedTargets = ToListSafe(report.LockedByMeDeletedTargets);
            var needsLockTargets = ToListSafe(report.NeedsLockUnlockedTargets);
            var missingTargets = ToListSafe(report.MissingTargets);

            if (hardBlockers.Count > 0)
            {
                var sb = new StringBuilder(Math.Min(hardBlockers.Count, 4096) * 64 + 256);
                sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
                sb.AppendLine($"<color={SVNColors.Error}><b>  {EscapeRichText(safeOperation.ToUpperInvariant())} BLOCKED ({hardBlockers.Count} BLOCKER(S))</b></color>");
                sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");

                foreach (string blocker in hardBlockers)
                    sb.AppendLine($"  <color={SVNColors.Error}>- {EscapeRichText(blocker)}</color>");


                sb.AppendLine($"<color={SVNColors.Error}><b>=========================================</b></color>");
                Log(sb.ToString());
            }

            if (lockedTargets.Count > 0)
            {
                var owners = ToListSafe(report.LockedByOtherOwners?.Values)
                    .Where(o => !string.IsNullOrWhiteSpace(o))
                    .Select(o => o.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(o => o, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                string ownerPart = string.Empty;
                if (owners.Count > 0)
                {
                    string shownOwners = string.Join(
                        ", ",
                        owners.Select(EscapeRichText));


                    ownerPart = $" Owner: {shownOwners}.";
                }

                Log($"<color={SVNColors.Warning}><b>[Lock]</b> {lockedTargets.Count} item(s) locked by another user will be skipped in this commit.{ownerPart}</color>");
                LogPathList(lockedTargets, SVNColors.Warning);
                Log($"<color={SVNColors.Dim}>Steal or release the lock in the Lock panel if those changes must be included.</color>");
            }

            if (lockedByMeDeletedTargets.Count > 0)
            {
                Log($"<color={SVNColors.Warning}><b>[Lock]</b> {lockedByMeDeletedTargets.Count} deleted item(s) still hold your lock and will be skipped in this commit:</color>");
                LogPathList(lockedByMeDeletedTargets, SVNColors.Warning);
                Log($"<color={SVNColors.Dim}>Unlock them first, then commit again to include the deletion. Committing a deletion of a locked path fails with E160037.</color>");
            }

            if (needsLockTargets.Count > 0)
            {
                Log($"<color={SVNColors.Warning}><b>[Needs-Lock]</b> {needsLockTargets.Count} item(s) without your lock will be skipped:</color>");
                LogPathList(needsLockTargets, SVNColors.Warning);
            }

            if (missingTargets.Count > 0)
            {
                Log($"<color={SVNColors.Warning}><b>[Missing]</b> {missingTargets.Count} missing item(s) will be skipped:</color>");
                LogPathList(missingTargets, SVNColors.Warning);
            }

            if (warnings.Count > 0)
            {
                var sb = new StringBuilder(Math.Min(warnings.Count, 4096) * 64 + 128);
                sb.AppendLine($"<color={SVNColors.Warning}><b>[Pre-Commit Guard] {warnings.Count} warning(s):</b></color>");

                foreach (string warning in warnings)
                    sb.AppendLine($"  <color={SVNColors.Warning}>- {EscapeRichText(warning)}</color>");


                Log(sb.ToString());
            }
        }

        private void LogPathList(List<string> paths, string color)
        {
            if (paths == null || paths.Count == 0)
                return;

            var sb = new StringBuilder(Math.Min(paths.Count, 4096) * 64 + 64);

            foreach (string path in paths)
                sb.AppendLine($"  <color={color}>- {EscapeRichText(path)}</color>");


            Log(sb.ToString());
        }

        private void Log(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            try { _ui?.Log(message); }
            catch { }
        }

        private static List<string> ToListSafe(IEnumerable<string> values)
        {
            if (values == null)
                return new List<string>();

            try
            {
                return values
                    .Where(v => v != null)
                    .ToList();
            }
            catch
            {
                return new List<string>();
            }
        }

        #endregion

        #region Evaluation

        public async Task<SVNPreCommitGuardReport> EvaluateAsync(
            string root,
            IEnumerable<string> targetRelPaths,
            CancellationToken token,
            Dictionary<string, (string status, string size)> freshStatusDict = null)
        {
            var report = new SVNPreCommitGuardReport();

            token.ThrowIfCancellationRequested();

            if (!ValidateRoot(root, out string normalizedRoot))
            {
                report.HardBlockers.Add(
                    "[Path] Working directory is not set or does not exist.");
                return report;
            }

            if (_manager != null && !IsManagerRootCurrent(normalizedRoot))
            {
                report.HardBlockers.Add(
                    "[Path] Working directory changed before the pre-commit check. Retry the commit.");
                return report;
            }

            var targets = new List<string>();
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int invalidTargetCount = 0;

            if (targetRelPaths != null)
            {
                foreach (string rawTarget in targetRelPaths)
                {
                    token.ThrowIfCancellationRequested();

                    if (string.IsNullOrWhiteSpace(rawTarget))
                        continue;

                    if (!NormalizeTargetPath(normalizedRoot, rawTarget, out string target))
                    {
                        invalidTargetCount++;
                        continue;
                    }

                    if (seenTargets.Add(target))
                        targets.Add(target);
                }
            }

            if (invalidTargetCount > 0)
            {
                report.HardBlockers.Add(
                    $"[Path] {invalidTargetCount} commit target(s) are invalid or outside the working copy.");
            }

            if (targets.Count == 0)
                return report;

            bool statusIsFresh = freshStatusDict != null;
            var statusDict = freshStatusDict ?? _manager?.CurrentStatusDict;
            var normalizedStatus = BuildNormalizedStatus(
                normalizedRoot,
                statusDict,
                token,
                out bool statusSnapshotFailed);

            if (statusSnapshotFailed)
            {
                statusIsFresh = false;
                report.Warnings.Add(
                    "Status data changed during the pre-commit check, so conflict and missing checks may be incomplete.");
            }
            else if (!statusIsFresh)
            {
                report.Warnings.Add(
                    "Fresh status was not available. Conflict and missing checks used cached status data.");
            }

            string me = NormalizeCurrentUser(_manager?.CurrentUserName);

            var lockTask = VerifyLocksAsync(normalizedRoot, me, token);
            var protectedTask = GetProtectedPathsSafeAsync(normalizedRoot, token);
            var localTokenTask = GetLocalLockTokenPathsAsync(normalizedRoot, token);

            await Task.WhenAll(lockTask, protectedTask, localTokenTask).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();

            LockVerificationResult lockResult = lockTask.Result;
            ProtectedPathsResult protectedResult = protectedTask.Result;
            HashSet<string> localTokenPaths = localTokenTask.Result;

            if (_manager != null && !IsManagerRootCurrent(normalizedRoot))
            {
                report.HardBlockers.Add(
                    "[Path] Working directory changed during the pre-commit check. Retry the commit.");
                return report;
            }

            if (lockResult.FromCache)
            {
                report.Warnings.Add(
                    $"Could not verify server locks ({FormatErrorForLog(lockResult.Error)}). Cached lock data was used.");
            }
            else if (!lockResult.Verified)
            {
                report.HardBlockers.Add(
                    $"[Lock] Could not verify server locks ({FormatErrorForLog(lockResult.Error)}) and no valid cached lock data is available. Check connection and retry.");
            }

            HashSet<string> protectedSet = protectedResult.Paths;
            if (protectedSet == null)
            {
                report.HardBlockers.Add(
                    $"[Needs-Lock] Could not verify svn:needs-lock paths ({FormatErrorForLog(protectedResult.Error)}). Retry the commit.");
            }

            Dictionary<string, string> normalizedLocks =
                lockResult.Owners ??
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var missingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lockedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var lockedByMeDeletedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needsLockSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int conflictCount = 0;
            int obstructedCount = 0;

            foreach (string target in targets)
            {
                token.ThrowIfCancellationRequested();

                normalizedStatus.TryGetValue(target, out string status);
                status = status ?? string.Empty;

                bool ancestorConflict = false;
                bool ancestorObstructed = false;
                bool ancestorMissing = false;

                foreach (string ancestor in GetAncestorPaths(target))
                {
                    if (!normalizedStatus.TryGetValue(ancestor, out string ancestorStatus) ||
                        string.IsNullOrEmpty(ancestorStatus))
                    {
                        continue;
                    }

                    if (ancestorStatus.IndexOf('C') >= 0)
                        ancestorConflict = true;
                    else if (ancestorStatus.IndexOf('~') >= 0)
                        ancestorObstructed = true;

                    if (statusIsFresh && ancestorStatus.IndexOf('!') >= 0)
                        ancestorMissing = true;
                }

                bool hasConflict =
                    status.IndexOf('C') >= 0 || ancestorConflict;

                bool hasObstructed =
                    status.IndexOf('~') >= 0 || ancestorObstructed;

                if (hasConflict)
                    conflictCount++;
                else if (hasObstructed)
                    obstructedCount++;

                bool isMissing =
                    statusIsFresh &&
                    (status.IndexOf('!') >= 0 || ancestorMissing);

                if (isMissing && missingSet.Add(target))
                    report.MissingTargets.Add(target);

                // Kategorie pomijania sa rozlaczne: konflikt/obstructed
                // blokuje calosc, missing pomija target, dopiero potem
                // lock i needs-lock.
                if (hasConflict || hasObstructed || isMissing)
                    continue;

                bool hasLock = normalizedLocks.TryGetValue(target, out string owner);
                owner = (owner ?? string.Empty).Trim();

                bool isMine = IsLockMine(owner, me);
                bool hasLocalToken = localTokenPaths.Contains(target);

                if (hasLock && (!isMine || !hasLocalToken))
                {
                    if (lockedSet.Add(target))
                    {
                        report.LockedByOtherTargets.Add(target);
                        report.LockedByOtherOwners[target] = owner;
                    }

                    continue;
                }

                // Wlasny lock z tokenem na pliku D tez blokuje commit:
                // serwer odrzuca usuniecie zablokowanej sciezki przez
                // E160037, lock trzeba zdjac przed commitem usuniecia.
                // Pomijamy tylko ten target, reszta commita idzie dalej.
                if (hasLock && isMine && hasLocalToken &&
                    IsDeleteOnlyStatus(status))
                {
                    if (lockedByMeDeletedSet.Add(target))
                        report.LockedByMeDeletedTargets.Add(target);

                    continue;
                }

                if (protectedSet != null &&
                    protectedSet.Contains(target) &&
                    !hasLocalToken &&
                    ShouldSkipNeedsLockTarget(status, statusIsFresh))
                {
                    if (needsLockSet.Add(target))
                        report.NeedsLockUnlockedTargets.Add(target);
                }
            }

            if (conflictCount > 0)
            {
                report.HardBlockers.Add(
                    $"[C] {conflictCount} conflicted item(s), or item(s) under a conflicted folder, must be resolved first.");
            }

            if (obstructedCount > 0)
            {
                report.HardBlockers.Add(
                    $"[~] {obstructedCount} obstructed item(s), or item(s) under an obstructed folder, must be fixed first.");
            }

            if (report.NeedsLockUnlockedTargets.Count > 0)
            {
                report.Warnings.Add(
                    $"{report.NeedsLockUnlockedTargets.Count} item(s) have svn:needs-lock without your lock and will be skipped.");
            }

            if (report.MissingTargets.Count > 0)
            {
                report.Warnings.Add(
                    $"{report.MissingTargets.Count} missing item(s), or item(s) under a missing folder, will be skipped. Restore or schedule them for deletion first.");
            }

            if (report.LockedByMeDeletedTargets.Count > 0)
            {
                report.Warnings.Add(
                    $"{report.LockedByMeDeletedTargets.Count} deleted item(s) still hold your lock and will be skipped. Unlock them first, then commit again to include the deletion.");
            }

            if (string.IsNullOrWhiteSpace(me) &&
                (report.LockedByOtherTargets.Count > 0 ||
                 report.NeedsLockUnlockedTargets.Count > 0))
            {
                report.Warnings.Add(
                    "Current SVN user is not set, so existing locks cannot be treated as yours.");
            }

            return report;
        }

        private static Dictionary<string, string> BuildNormalizedStatus(
            string root,
            Dictionary<string, (string status, string size)> statusDict,
            CancellationToken token,
            out bool snapshotFailed)
        {
            snapshotFailed = false;

            var result = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            if (statusDict == null)
                return result;

            List<KeyValuePair<string, (string status, string size)>> snapshot;

            try
            {
                snapshot = statusDict.ToList();
            }
            catch (InvalidOperationException)
            {
                snapshotFailed = true;
                return result;
            }

            foreach (var kv in snapshot)
            {
                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;

                if (!NormalizeTargetPath(root, kv.Key, out string path))
                    continue;

                result.TryGetValue(path, out string existing);
                result[path] = MergeStatus(existing, kv.Value.status);
            }

            return result;
        }

        private static string MergeStatus(string existing, string current)
        {
            if (string.IsNullOrEmpty(current))
                return existing ?? string.Empty;

            var sb = new StringBuilder(
                (existing?.Length ?? 0) + current.Length);

            if (!string.IsNullOrEmpty(existing))
                sb.Append(existing);

            foreach (char c in current)
            {
                if (char.IsWhiteSpace(c))
                    continue;

                if (sb.ToString().IndexOf(c) < 0)
                    sb.Append(c);
            }

            return sb.ToString();
        }

        private static bool ShouldSkipNeedsLockTarget(
            string status,
            bool statusIsFresh)
        {
            string st = (status ?? string.Empty).Trim();

            if (st.Length == 0)
            {
                // Swiezy status bez wpisu znaczy czysty target.
                // Bez swiezego statusu nie wiemy, czy jest zmodyfikowany.
                return !statusIsFresh;
            }

            if (st.IndexOf('?') >= 0 ||
                st.IndexOf('I') >= 0 ||
                st.IndexOf('!') >= 0 ||
                st.IndexOf('C') >= 0 ||
                st.IndexOf('~') >= 0)
            {
                return false;
            }

            bool isAdded =
                st.IndexOf('A') >= 0 &&
                st.IndexOf('D') < 0 &&
                st.IndexOf('R') < 0;

            if (isAdded)
                return false;

            bool isDeleted =
                st.IndexOf('D') >= 0 &&
                st.IndexOf('A') < 0 &&
                st.IndexOf('M') < 0 &&
                st.IndexOf('R') < 0;

            if (isDeleted)
                return false;

            return true;
        }

        private static bool IsDeleteOnlyStatus(string status)
        {
            string st = (status ?? string.Empty).Trim();

            return st.IndexOf('D') >= 0 &&
                   st.IndexOf('A') < 0 &&
                   st.IndexOf('M') < 0 &&
                   st.IndexOf('R') < 0;
        }

        #endregion

        #region Lock Verification

        private async Task<LockVerificationResult> VerifyLocksAsync(
            string root,
            string me,
            CancellationToken token)
        {
            var result = new LockVerificationResult
            {
                Owners = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase),
                Error = "lock verification unavailable"
            };

            if (_manager == null)
            {
                result.Error = "SVNManager unavailable";
                return result;
            }

            if (!IsManagerRootCurrent(root))
            {
                result.Error = "working directory changed";
                return result;
            }

            var lockModule = GetModuleSafe<SVNLock>();

            if (lockModule != null)
            {
                try
                {
                    using (var guardCts =
                           CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        guardCts.CancelAfter(LockVerificationTimeout);

                        List<SVNLockDetails> locks = await lockModule
                            .GetDetailedLocks(root, guardCts.Token)
                            .ConfigureAwait(false);

                        token.ThrowIfCancellationRequested();

                        if (locks != null)
                        {
                            if (!IsManagerRootCurrent(root))
                            {
                                result.Error = "working directory changed";
                                return result;
                            }

                            result.Owners = BuildLockOwners(
                                locks
                                    .Where(l => l != null)
                                    .Select(l => (
                                        rawPath: !string.IsNullOrWhiteSpace(l.Path)
                                            ? l.Path
                                            : l.FullPath,
                                        owner: l.Owner)),
                                root,
                                me);

                            result.Verified = true;
                            result.Error = null;
                            return result;
                        }

                        result.Error = "lock data unavailable";
                    }
                }
                catch (OperationCanceledException)
                    when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    result.Error =
                        $"lock verification timed out ({LockVerificationTimeout.TotalSeconds:0}s)";
                }
                catch (Exception ex)
                {
                    result.Error = ex.Message;
                }
            }
            else
            {
                result.Error = "SVNLock module not found";
            }

            // Fallback tylko na wazny cache i tylko gdy root nadal
            // jest biezacym projektem managera.
            try
            {
                var cache = _manager.LockCache;

                if (cache != null &&
                    cache.IsValid() &&
                    IsManagerRootCurrent(root))
                {
                    var snapshot = await SnapshotLockCacheAsync(cache, token)
                        .ConfigureAwait(false);

                    if (snapshot != null)
                    {
                        result.Owners = BuildLockOwners(
                            snapshot.Select(kv => (
                                rawPath: !string.IsNullOrWhiteSpace(kv.Value?.Path)
                                    ? kv.Value.Path
                                    : kv.Key,
                                owner: kv.Value?.Owner)),
                            root,
                            me);

                        result.Verified = true;
                        result.FromCache = true;
                        return result;
                    }
                }
            }
            catch (OperationCanceledException)
                when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Error =
                    $"{result.Error}; cached lock data unavailable ({ex.Message})";
            }

            return result;
        }

        private static async Task<List<KeyValuePair<string, SVNLockDetails>>>
            SnapshotLockCacheAsync(
                SVNLockCache cache,
                CancellationToken token)
        {
            var locksDict = cache?.Locks;
            if (locksDict == null)
                return null;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                token.ThrowIfCancellationRequested();

                try
                {
                    return locksDict.ToList();
                }
                catch (InvalidOperationException) when (attempt == 0)
                {
                    await Task.Yield();
                }
            }

            return null;
        }

        private static Dictionary<string, string> BuildLockOwners(
            IEnumerable<(string rawPath, string owner)> entries,
            string root,
            string me)
        {
            var result = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

            if (entries == null)
                return result;

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.rawPath))
                    continue;

                if (!NormalizeTargetPath(root, entry.rawPath, out string path))
                    continue;

                string owner = (entry.owner ?? string.Empty).Trim();

                if (result.TryGetValue(path, out string existingOwner))
                    result[path] = MergeLockOwner(existingOwner, owner, me);
                else
                    result[path] = owner;
            }

            return result;
        }

        private static string MergeLockOwner(
            string existingOwner,
            string newOwner,
            string me)
        {
            string existing = (existingOwner ?? string.Empty).Trim();
            string incoming = (newOwner ?? string.Empty).Trim();

            bool existingMine = IsLockMine(existing, me);
            bool incomingMine = IsLockMine(incoming, me);

            // Duplikat tego samego path: cudzy lock wygrywa z moim,
            // a lock bez wlasciciela wygrywa z moim jako nieznany.
            if (!existingMine && existing.Length > 0)
                return existing;

            if (!incomingMine && incoming.Length > 0)
                return incoming;

            if (existing.Length == 0 || incoming.Length == 0)
                return string.Empty;

            return existing;
        }

        #endregion

        #region Protected Paths

        private async Task<ProtectedPathsResult> GetProtectedPathsSafeAsync(
            string root,
            CancellationToken token)
        {
            var result = new ProtectedPathsResult
            {
                Paths = null,
                Error = "protected path list unavailable"
            };

            try
            {
                HashSet<string> rawProtected;

                using (var guardCts =
                       CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    guardCts.CancelAfter(ProtectedPathsTimeout);

                    rawProtected = await SvnRunner
                        .GetProtectedPathsAsync(root, guardCts.Token)
                        .ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();

                if (rawProtected == null)
                    return result;

                var protectedSet = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

                foreach (string rawPath in rawProtected)
                {
                    token.ThrowIfCancellationRequested();

                    if (string.IsNullOrWhiteSpace(rawPath))
                        continue;

                    if (NormalizeTargetPath(root, rawPath, out string path))
                        protectedSet.Add(path);
                }

                result.Paths = protectedSet;
                result.Error = null;
                return result;
            }
            catch (OperationCanceledException)
                when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                result.Error =
                    $"svn:needs-lock verification timed out ({ProtectedPathsTimeout.TotalSeconds:0}s)";
                return result;
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }
        }

        #endregion

        #region Helpers

        private T GetModuleSafe<T>() where T : SVNBase
        {
            return _manager != null ? _manager.GetModule<T>() : null;
        }

        private async Task<HashSet<string>> GetLocalLockTokenPathsAsync(
            string root,
            CancellationToken token)
        {
            var result = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            try
            {
                string xml = await SvnRunner.RunAsync(
                    new List<string> { "status", "--xml" },
                    root,
                    false,
                    token).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(xml))
                    return result;

                var doc = new System.Xml.XmlDocument();
                doc.LoadXml(xml);

                System.Xml.XmlNodeList entries =
                    doc.SelectNodes("//entry");

                if (entries == null)
                    return result;

                foreach (System.Xml.XmlNode entry in entries)
                {
                    token.ThrowIfCancellationRequested();

                    // Token w tej kopii roboczej jest tylko wtedy,
                    // gdy lock siedzi pod wc-status, a nie repos-status.
                    if (entry.SelectSingleNode("wc-status/lock/token") == null)
                        continue;

                    string path =
                        entry.Attributes?["path"]?.Value;

                    if (string.IsNullOrWhiteSpace(path))
                        continue;

                    if (NormalizeTargetPath(root, path, out string normalized))
                        result.Add(normalized);
                }
            }
            catch (OperationCanceledException)
                when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Brak listy tokenow = bezpiecznie pomijamy
                // pliki z lockiem i needs-lock.
                result.Clear();
            }

            return result;
        }

        private bool IsManagerRootCurrent(string root)
        {
            string currentRoot = NormalizeRootLocal(_manager?.WorkingDir);

            return string.Equals(
                root,
                currentRoot,
                StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeCurrentUser(string userName)
        {
            string me = (userName ?? string.Empty).Trim();

            if (string.Equals(me, "Unknown", StringComparison.OrdinalIgnoreCase))
                return string.Empty;

            return me;
        }

        private static bool IsLockMine(string owner, string me)
        {
            return !string.IsNullOrWhiteSpace(owner) &&
                   !string.IsNullOrWhiteSpace(me) &&
                   owner.Trim().Equals(
                       me.Trim(),
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool ValidateRoot(string root, out string normalizedRoot)
        {
            normalizedRoot = NormalizeRootLocal(root);

            if (string.IsNullOrWhiteSpace(normalizedRoot))
                return false;

            try
            {
                string native = normalizedRoot.Replace(
                    '/',
                    Path.DirectorySeparatorChar);

                return Directory.Exists(native);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeRootLocal(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return string.Empty;

            string normalized = root.Trim().Replace('\\', '/');

            if (normalized.Length == 2 &&
                char.IsLetter(normalized[0]) &&
                normalized[1] == ':')
            {
                return string.Empty;
            }

            try
            {
                normalized = Path.GetFullPath(
                        normalized.Replace('/', Path.DirectorySeparatorChar))
                    .Replace('\\', '/');
            }
            catch
            {
                // Zostaw znormalizowana forme tekstowa.
            }

            if (normalized.Length > 3)
                normalized = normalized.TrimEnd('/');

            return normalized;
        }

        private static bool NormalizeTargetPath(
            string root,
            string rawPath,
            out string normalized)
        {
            normalized = null;

            if (string.IsNullOrWhiteSpace(rawPath))
                return false;

            string path = StripSurroundingQuotes(rawPath.Trim())
                .Replace('\\', '/')
                .Trim();

            if (string.IsNullOrWhiteSpace(path))
                return false;

            if (string.Equals(
                    path,
                    ".svn-root",
                    StringComparison.OrdinalIgnoreCase))
            {
                normalized = ".";
                return true;
            }

            if (path.StartsWith(
                    ".svn-root/",
                    StringComparison.OrdinalIgnoreCase))
            {
                path = path.Substring(".svn-root/".Length);
            }

            if (Path.IsPathRooted(path))
            {
                string rootedPath = path;

                try
                {
                    rootedPath = Path.GetFullPath(
                            path.Replace('/', Path.DirectorySeparatorChar))
                        .Replace('\\', '/');
                }
                catch
                {
                    rootedPath = path;
                }

                string relative = MakeRelative(root, rootedPath);
                if (relative == null)
                    return false;

                path = relative;

                if (string.IsNullOrWhiteSpace(path))
                {
                    normalized = ".";
                    return true;
                }
            }
            else if (IsDriveRelativePath(path))
            {
                return false;
            }

            var segments = new List<string>();

            foreach (string segment in path.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                    continue;

                if (segment == "..")
                {
                    if (segments.Count == 0)
                        return false;

                    segments.RemoveAt(segments.Count - 1);
                    continue;
                }

                segments.Add(segment);
            }

            normalized = segments.Count == 0
                ? "."
                : string.Join("/", segments);

            if (string.Equals(
                    normalized,
                    ".svn-root",
                    StringComparison.OrdinalIgnoreCase))
            {
                normalized = ".";
            }

            return true;
        }

        private static bool IsDriveRelativePath(string path)
        {
            return path.Length >= 2 &&
                   char.IsLetter(path[0]) &&
                   path[1] == ':' &&
                   (path.Length == 2 || path[2] != '/');
        }

        private static string StripSurroundingQuotes(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2)
                return value ?? string.Empty;

            char first = value[0];
            char last = value[value.Length - 1];

            if ((first == '"' && last == '"') ||
                (first == '\'' && last == '\''))
            {
                return value.Substring(1, value.Length - 2).Trim();
            }

            return value;
        }

        private static List<string> GetAncestorPaths(string path)
        {
            var result = new List<string>();

            if (string.IsNullOrWhiteSpace(path) || path == ".")
                return result;

            result.Add(".");

            string[] parts = path.Split('/');
            string current = string.Empty;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                current = string.IsNullOrEmpty(current)
                    ? parts[i]
                    : current + "/" + parts[i];

                result.Add(current);
            }

            return result;
        }

        private static string EscapeRichText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
                return text;

            var sb = new StringBuilder(text.Length + 32);

            foreach (char c in text)
            {
                if (c == '<')
                    sb.Append("<noparse><</noparse>");
                else if (c == '>')
                    sb.Append("<noparse>></noparse>");
                else
                    sb.Append(c);
            }

            return sb.ToString();
        }

        private static string FormatErrorForLog(string text)
        {
            return string.IsNullOrEmpty(text)
                ? "unknown error"
                : text;
        }

        private sealed class LockVerificationResult
        {
            public Dictionary<string, string> Owners;
            public bool Verified;
            public bool FromCache;
            public string Error;
        }

        private sealed class ProtectedPathsResult
        {
            public HashSet<string> Paths;
            public string Error;
        }

        #endregion
    }
}