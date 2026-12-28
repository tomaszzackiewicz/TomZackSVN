using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TMPro;

namespace SVN.Core
{
    public sealed class SvnPathDetectResult
    {
        public bool Ok;
        public string RepoRoot;
        public string RelativeUrl;
        public long Revision;
        public bool IsContainerCheckout;
        public string Message;
    }

    public static class SvnPathSettingsOperations
    {
        public static void PushToUi(SVNUI ui, SvnPathSettings s)
        {
            if (ui == null || s == null) return;

            ui.SettingsRepoRootUrlInput?.SetTextWithoutNotify(s.RepoRootUrl ?? string.Empty);
            ui.SettingsLayoutRootInput?.SetTextWithoutNotify(s.LayoutRoot ?? string.Empty);
            ui.SettingsWcAnchorInput?.SetTextWithoutNotify(s.WcAnchorLocalPath ?? string.Empty);
            ui.SettingsTrunkPathInput?.SetTextWithoutNotify(Def(s.TrunkPath, "trunk"));
            ui.SettingsBranchesPathInput?.SetTextWithoutNotify(Def(s.BranchesPath, "branches"));
            ui.SettingsTagsPathInput?.SetTextWithoutNotify(Def(s.TagsPath, "tags"));
        }

        public static bool TryPullFromUi(SVNUI ui, SvnPathSettings s, out string error)
        {
            error = null;

            if (ui == null || s == null)
            {
                error = "SVNUI or settings not available.";
                return false;
            }

            string repoRoot = Read(ui.SettingsRepoRootUrlInput);
            string layout = Read(ui.SettingsLayoutRootInput);
            string anchor = Read(ui.SettingsWcAnchorInput);
            string trunk = Def(Read(ui.SettingsTrunkPathInput), "trunk");
            string branches = Def(Read(ui.SettingsBranchesPathInput), "branches");
            string tags = Def(Read(ui.SettingsTagsPathInput), "tags");

            if (repoRoot.Length > 0 && !IsSupportedRepoRoot(repoRoot))
            {
                error = "Repo root must be a full URL (svn+ssh://, https://, svn://, file://).";
                return false;
            }

            if (layout.Length > 0)
            {
                if (!SvnLayoutResolver.TryNormalizeRepoPath(layout, out string norm, out string err))
                {
                    error = $"Layout root: {err}";
                    return false;
                }
                layout = norm;
            }

            if (!SvnLayoutResolver.TryNormalizeRepoPath(trunk, out string trunkNorm, out string trunkErr))
            {
                error = $"Trunk path: {trunkErr}";
                return false;
            }

            if (!SvnLayoutResolver.TryNormalizeRepoPath(branches, out string branchesNorm, out string branchesErr))
            {
                error = $"Branches path: {branchesErr}";
                return false;
            }

            if (!SvnLayoutResolver.TryNormalizeRepoPath(tags, out string tagsNorm, out string tagsErr))
            {
                error = $"Tags path: {tagsErr}";
                return false;
            }

            if (anchor.Length > 0 && anchor.Replace('\\', '/').Split('/').Any(seg => seg == "." || seg == ".."))
            {
                error = "WC anchor must not contain '.' or '..'.";
                return false;
            }

            s.RepoRootUrl = repoRoot;
            s.LayoutRoot = layout;
            s.WcAnchorLocalPath = anchor.Replace('\\', '/').Trim('/');
            s.TrunkPath = trunkNorm;
            s.BranchesPath = branchesNorm;
            s.TagsPath = tagsNorm;

            return true;
        }

        public static void SaveFromUi(SVNUI ui, string workingDir)
        {
            SvnPathSettings s = SvnPathSettings.LoadFor(workingDir);
            if (s == null)
                throw new SvnPathException("Failed to load path settings.");

            if (!TryPullFromUi(ui, s, out string error))
                throw new SvnPathException(error);

            if (!string.IsNullOrWhiteSpace(workingDir))
                s.GetOperationDir(workingDir);

            s.SaveFor(workingDir);
            SvnPathSettings.InvalidateCache();
        }

        public static async Task<SvnPathDetectResult> DetectAsync(
            SVNManager manager,
            SvnPathSettings s,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            var result = new SvnPathDetectResult();

            if (manager == null || string.IsNullOrWhiteSpace(manager.WorkingDir))
            {
                result.Message = "Load a project first (WorkingDir is empty).";
                return result;
            }

            SvnWcInfo wc = await SvnWcInfo.ReadAsync(manager.WorkingDir, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            result.RepoRoot = wc?.RepoRoot;
            result.RelativeUrl = wc?.RelativeUrl;
            result.Revision = wc?.Revision ?? 0;
            result.IsContainerCheckout = wc?.IsContainerCheckout(s) ?? false;

            if (string.IsNullOrWhiteSpace(result.RepoRoot))
            {
                result.Message = "svn info did not return Repository Root.";
                return result;
            }

            string trunkPath = s?.TrunkPath ?? "trunk";
            string trunkRepoPath = s?.TrunkRepoPath ?? trunkPath;

            result.Ok = true;
            result.Message = result.IsContainerCheckout
                ? $"WC is at '{wc.RelativeUrl}' (root/container). " +
                  $"Set WC anchor = '{trunkPath}' or checkout ^/{trunkRepoPath}."
                : $"OK: {wc.RelativeUrl} @ r{wc.Revision}. Anchor is correct.";

            return result;
        }

        public static async Task<SvnAncestryReport> ValidateAsync(
            SVNManager manager,
            SvnPathSettings s,
            string sourceInput,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();

            if (manager == null || string.IsNullOrWhiteSpace(manager.WorkingDir))
                throw new SvnPathException("Load a project first (WorkingDir is empty).");

            if (s == null)
                throw new SvnPathException("Path settings not available.");

            if (string.IsNullOrWhiteSpace(sourceInput))
                throw new SvnPathException("Enter source in Merge > Source (e.g. 'trunk' or 'branches/New').");

            string opDir = s.GetOperationDir(manager.WorkingDir);

            string effectiveRepoRoot = s.RepoRootUrl;
            if (string.IsNullOrWhiteSpace(effectiveRepoRoot))
            {
                SvnWcInfo wc = await SvnWcInfo.ReadAsync(opDir, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                effectiveRepoRoot = wc?.RepoRoot;
            }

            SvnPathSettings effectiveSettings = CloneWithRepoRoot(s, effectiveRepoRoot);
            string repoPath = SvnLayoutResolver.ResolveSourceRepoPath(sourceInput, effectiveSettings);

            return await SvnAncestryGate.ValidateAsync(opDir, effectiveSettings, repoPath, token).ConfigureAwait(false);
        }

        private static SvnPathSettings CloneWithRepoRoot(SvnPathSettings source, string repoRoot)
        {
            return new SvnPathSettings
            {
                RepoRootUrl = !string.IsNullOrWhiteSpace(repoRoot) ? repoRoot : source.RepoRootUrl,
                LayoutRoot = source.LayoutRoot,
                WcAnchorLocalPath = source.WcAnchorLocalPath,
                TrunkPath = source.TrunkPath,
                BranchesPath = source.BranchesPath,
                TagsPath = source.TagsPath
            };
        }

        public static void LogReport(SvnAncestryReport report, Action<string> logger = null)
        {
            if (report == null) return;

            logger ??= msg =>
            {
                if (!SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogLine(msg);
            };

            if (report.Info != null)
            {
                foreach (string i in report.Info)
                    logger($"[Ancestry] {EscapeForTMP(i)}");
            }

            if (report.Warnings != null)
            {
                foreach (string w in report.Warnings)
                    logger($"<color=#FFAA00>[Ancestry]</color> {EscapeForTMP(w)}");
            }

            if (report.Errors != null)
            {
                foreach (string e in report.Errors)
                    logger($"<color=#FF5555>[Ancestry]</color> {EscapeForTMP(e)}");
            }
        }

        private static string Read(TMP_InputField f) => f?.text?.Trim() ?? string.Empty;

        private static string Def(string v, string fallback) =>
            string.IsNullOrWhiteSpace(v) ? fallback : v.Trim().Trim('/');

        private static bool IsSupportedRepoRoot(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri uri)) return false;

            return uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals("svn", StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals("svn+ssh", StringComparison.OrdinalIgnoreCase) ||
                   uri.Scheme.Equals("file", StringComparison.OrdinalIgnoreCase);
        }

        public static string GetCompactStatus(SvnPathSettings s)
        {
            if (s == null || string.IsNullOrWhiteSpace(s.RepoRootUrl))
                return "<color=#FF5555>Not configured</color>";

            string root = s.RepoRootUrl.Length > 40
                ? "..." + s.RepoRootUrl.Substring(s.RepoRootUrl.Length - 37)
                : s.RepoRootUrl;

            string anchor = string.IsNullOrWhiteSpace(s.WcAnchorLocalPath)
                ? "<color=#FFAA00>none</color>"
                : EscapeForTMP(s.WcAnchorLocalPath);

            string trunk = EscapeForTMP(Def(s.TrunkPath, "trunk"));
            return $"Root: {EscapeForTMP(root)} | Anchor: {anchor} | Trunk: {trunk}";
        }

        public static void RefreshPathStatus(SVNUI ui)
        {
            if (ui == null) return;

            SvnPathSettings s = SvnPathSettings.LoadFor(SVNManager.Instance?.WorkingDir);
            string status = GetCompactStatus(s);

            if (ui.BranchPathStatusText != null)
                ui.BranchPathStatusText.text = status;

            if (ui.MergePathStatusText != null)
                ui.MergePathStatusText.text = status;
        }

        private static string EscapeForTMP(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
            return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }
    }
}
