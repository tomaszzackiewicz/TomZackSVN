using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SVN.Core
{
    [Serializable]
    public class SvnPathSettings
    {
        public string RepoRootUrl = "";
        public bool AutoDetectRepoRoot = true;
        public string LayoutRoot = "";
        public string TrunkPath = "trunk";
        public string BranchesPath = "branches";
        public string TagsPath = "tags";
        public string WcAnchorLocalPath = "";
        public string MergeSourcePath = "";

        public string LayoutRootNorm => (LayoutRoot ?? "").Trim().Replace('\\', '/').Trim('/');
        public string TrunkRepoPath => Join(LayoutRootNorm, Def(TrunkPath, "trunk"));
        public string BranchesRepoPath => Join(LayoutRootNorm, Def(BranchesPath, "branches"));
        public string TagsRepoPath => Join(LayoutRootNorm, Def(TagsPath, "tags"));

        public string TrunkUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, TrunkRepoPath);
        public string BranchesUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, BranchesRepoPath);
        public string TagsUrl => SvnLayoutResolver.BuildUrl(RepoRootUrl, TagsRepoPath);

        private static readonly Dictionary<string, SvnPathSettings> Cache =
            new Dictionary<string, SvnPathSettings>(StringComparer.OrdinalIgnoreCase);

        private const string SessionKey = "";

        public static void InvalidateCache() => Cache.Clear();

        public static SvnPathSettings Load() => LoadFor(SVNManager.Instance?.WorkingDir);

        public void Save() => SaveFor(SVNManager.Instance?.WorkingDir);

        public void SaveFor(string workingDir)
        {
            string key = Norm(workingDir);

            if (key.Length == 0)
            {
                Cache[SessionKey] = Clone();
                //SVNLogBridge.LogLine("<color=#FFAA00>[Paths]</color> No project loaded — settings kept for this session only.");
                return;
            }

            try
            {
                ProjectSettings.UpdateProject(key, WriteTo);
                Cache[key] = Clone();
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogLine($"<color=#FF5555>[Paths]</color> Failed to save to ProjectSettings: {ex.Message}");
                Cache[key] = Clone();
            }
        }

        public void ReadFrom(SVNProject p)
        {
            if (p == null) return;

            RepoRootUrl = p.repoRootUrl ?? "";
            AutoDetectRepoRoot = p.autoDetectRepoRoot;
            LayoutRoot = p.layoutRoot ?? "";
            TrunkPath = Def(p.trunkPath, "trunk");
            BranchesPath = Def(p.branchesPath, "branches");
            TagsPath = Def(p.tagsPath, "tags");
            WcAnchorLocalPath = p.wcAnchorLocalPath ?? "";
            MergeSourcePath = p.mergeSourcePath ?? "";
        }

        public void WriteTo(SVNProject p)
        {
            if (p == null) return;

            p.repoRootUrl = RepoRootUrl ?? "";
            p.autoDetectRepoRoot = AutoDetectRepoRoot;
            p.layoutRoot = LayoutRootNorm;
            p.trunkPath = Def(TrunkPath, "trunk");
            p.branchesPath = Def(BranchesPath, "branches");
            p.tagsPath = Def(TagsPath, "tags");
            p.wcAnchorLocalPath = (WcAnchorLocalPath ?? "").Trim().Replace('\\', '/').Trim('/');
            p.mergeSourcePath = MergeSourcePath ?? "";
        }

        public SvnPathSettings Clone() => (SvnPathSettings)MemberwiseClone();

        public string GetOperationDir(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                throw new SvnPathException("WorkingDir is empty — load a project first.");

            string anchor = (WcAnchorLocalPath ?? "").Trim().Replace('\\', '/').Trim('/');
            if (anchor.Length == 0) return workingDir;

            if (anchor.Split('/').Any(s => s == ".." || s == "."))
                throw new SvnPathException("WC anchor must not contain '.' or '..'.");

            string root = Path.GetFullPath(workingDir);
            string full = Path.GetFullPath(
                Path.Combine(root, anchor.Replace('/', Path.DirectorySeparatorChar)));

            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new SvnPathException("WC anchor points outside the working copy.");

            if (!Directory.Exists(full))
                throw new SvnPathException($"WC anchor does not exist: {anchor}");

            if (!Directory.Exists(Path.Combine(full, ".svn")) &&
                !Directory.Exists(Path.Combine(root, ".svn")))
                throw new SvnPathException("Neither anchor nor root is an SVN working copy.");

            return full.Replace('\\', '/');
        }

        static SVNProject FindProject(string normalizedWorkingDir)
        {
            if (normalizedWorkingDir.Length == 0) return null;

            try
            {
                List<SVNProject> projects = ProjectSettings.LoadProjects();

                return projects?.Find(p =>
                    !string.IsNullOrEmpty(p.workingDir) &&
                    string.Equals(Norm(p.workingDir), normalizedWorkingDir, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                //SVNLogBridge.LogLine($"<color=#FFAA00>[Paths]</color> Failed to read ProjectSettings: {ex.Message}");
                return null;
            }
        }

        public static async Task<SvnPathSettings> LoadForAsync(string workingDir)
        {
            string key = Norm(workingDir);

            if (Cache.TryGetValue(key, out SvnPathSettings cached))
                return cached.Clone();

            SvnPathSettings settings = new SvnPathSettings();
            SVNProject project = FindProject(key);

            if (project != null)
                settings.ReadFrom(project);

            // === AUTO-DETECT: jeśli kluczowe pola są puste, wykryj automatycznie
            if (string.IsNullOrWhiteSpace(settings.WcAnchorLocalPath) ||
                string.IsNullOrWhiteSpace(settings.RepoRootUrl))
            {
                await AutoDetectSettingsAsync(settings, workingDir).ConfigureAwait(false);
            }

            Cache[key] = settings.Clone();
            return settings;
        }

        // Zachowaj synchroniczną wersję dla kompatybilności
        public static SvnPathSettings LoadFor(string workingDir)
        {
            string key = Norm(workingDir);

            if (Cache.TryGetValue(key, out SvnPathSettings cached))
                return cached.Clone();

            SvnPathSettings settings = new SvnPathSettings();
            SVNProject project = FindProject(key);

            if (project != null)
                settings.ReadFrom(project);

            Cache[key] = settings.Clone();
            return settings;
        }

        private static async Task AutoDetectSettingsAsync(SvnPathSettings settings, string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir))
                return;

            try
            {
                // Krok 1: Pobierz info o working copy
                string infoXml = await SvnRunner.RunAsync(
                    "info --xml --non-interactive",
                    workingDir,
                    false,
                    CancellationToken.None).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(infoXml))
                    return;

                var doc = new System.Xml.XmlDocument();
                doc.LoadXml(infoXml);

                string relativeUrl = doc.SelectSingleNode("info/entry/relative-url")?.InnerText?.Trim();
                string repoRoot = doc.SelectSingleNode("info/entry/repository/root")?.InnerText?.Trim();

                if (!string.IsNullOrWhiteSpace(repoRoot))
                    settings.RepoRootUrl = repoRoot.TrimEnd('/');

                // Krok 2: Sprawdź czy working copy jest w rootcie repo
                if (relativeUrl == "^/" || string.IsNullOrWhiteSpace(relativeUrl))
                {
                    // Working copy jest w rootcie repo - wykryj strukturę
                    await DetectRepoStructureAsync(settings, workingDir).ConfigureAwait(false);
                }
                else
                {
                    // Working copy jest już w branchu/trunku - nie potrzebujemy anchora
                    settings.WcAnchorLocalPath = "";
                }

                // Krok 3: Zapisz wykryte ustawienia
                settings.SaveFor(workingDir);

                SVNLogBridge.LogLine(
                    $"<color=green>[Paths]</color> Auto-detected: Repo root='{settings.RepoRootUrl}', " +
                    $"WC anchor='{settings.WcAnchorLocalPath}', " +
                    $"Trunk='{settings.TrunkPath}', Branches='{settings.BranchesPath}', Tags='{settings.TagsPath}'");
            }
            catch (Exception ex)
            {
                SVNLogBridge.LogLine($"<color=#FFAA00>[Paths]</color> Auto-detect failed: {ex.Message}");
            }
        }

        private static async Task DetectRepoStructureAsync(SvnPathSettings settings, string workingDir)
        {
            // 1. ALWAYS set default values first
            settings.TrunkPath = "trunk";
            settings.BranchesPath = "branches";
            settings.TagsPath = "tags";
            settings.WcAnchorLocalPath = "trunk"; // Default assumption

            // 2. Check local folders (only as a hint)
            string trunkPath = System.IO.Path.Combine(workingDir, "trunk");
            string mainPath = System.IO.Path.Combine(workingDir, "main");
            string branchesPath = System.IO.Path.Combine(workingDir, "branches");
            string tagsPath = System.IO.Path.Combine(workingDir, "tags");

            if (System.IO.Directory.Exists(mainPath))
            {
                settings.TrunkPath = "main";
                settings.WcAnchorLocalPath = "main";
            }
            else if (System.IO.Directory.Exists(trunkPath))
            {
                settings.TrunkPath = "trunk";
                settings.WcAnchorLocalPath = "trunk";
            }

            if (System.IO.Directory.Exists(branchesPath))
                settings.BranchesPath = "branches";

            if (System.IO.Directory.Exists(tagsPath))
                settings.TagsPath = "tags";

            // 3. If trunk/main doesn't exist locally, check via svn list in repo
            if (!System.IO.Directory.Exists(trunkPath) && !System.IO.Directory.Exists(mainPath))
            {
                await DetectTrunkBySvnListAsync(settings, workingDir).ConfigureAwait(false);
            }

            // 4. Check for custom layout
            await DetectCustomLayoutAsync(settings, workingDir).ConfigureAwait(false);
        }

        private static async Task DetectTrunkBySvnListAsync(SvnPathSettings settings, string workingDir)
        {
            try
            {
                // Sprawdź co jest w repozytorium
                string listOutput = await SvnRunner.RunAsync(
                    $"list \"{settings.RepoRootUrl}\" --non-interactive",
                    workingDir,
                    false,
                    CancellationToken.None).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(listOutput))
                {
                    settings.WcAnchorLocalPath = "trunk"; // fallback
                    return;
                }

                var entries = listOutput
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().TrimEnd('/'))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();

                // Szukaj typowych nazw trunka
                string[] trunkNames = { "trunk", "main", "master", "src", "code", "source" };

                foreach (string name in trunkNames)
                {
                    if (entries.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        settings.WcAnchorLocalPath = name;
                        settings.TrunkPath = name;
                        return;
                    }
                }

                // Jeśli nie znaleziono typowego trunka, sprawdź czy jest tylko jeden folder
                if (entries.Count == 1 && !entries[0].Equals("branches", StringComparison.OrdinalIgnoreCase) &&
                    !entries[0].Equals("tags", StringComparison.OrdinalIgnoreCase))
                {
                    settings.WcAnchorLocalPath = entries[0];
                    settings.TrunkPath = entries[0];
                }
                else
                {
                    settings.WcAnchorLocalPath = "trunk"; // fallback
                }
            }
            catch
            {
                settings.WcAnchorLocalPath = "trunk"; // fallback
            }
        }

        private static async Task DetectCustomLayoutAsync(SvnPathSettings settings, string workingDir)
        {
            // Sprawdź czy repo ma niestandardowy layout (np. wiele projektów w jednym repo)
            try
            {
                string listOutput = await SvnRunner.RunAsync(
                    $"list \"{settings.RepoRootUrl}\" --non-interactive",
                    workingDir,
                    false,
                    CancellationToken.None).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(listOutput))
                    return;

                var entries = listOutput
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().TrimEnd('/'))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();

                // Jeśli w repo jest więcej niż typowe trunk/branches/tags, to jest layout z projektami
                bool hasTrunk = entries.Any(e => e.Equals("trunk", StringComparison.OrdinalIgnoreCase) ||
                                                 e.Equals("main", StringComparison.OrdinalIgnoreCase) ||
                                                 e.Equals("master", StringComparison.OrdinalIgnoreCase));
                bool hasBranches = entries.Contains("branches", StringComparer.OrdinalIgnoreCase);
                bool hasTags = entries.Contains("tags", StringComparer.OrdinalIgnoreCase);

                // Jeśli nie ma typowej struktury, może to być layout z projektami
                if (!hasTrunk && !hasBranches && !hasTags && entries.Count > 1)
                {
                    // Znajdź który projekt to nasz working copy
                    string currentUrl = await SvnRunner.GetRepoUrlAsync(workingDir, CancellationToken.None)
                        .ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(currentUrl))
                    {
                        string relativePath = currentUrl.Substring(settings.RepoRootUrl.Length).Trim('/');
                        string[] parts = relativePath.Split('/');

                        if (parts.Length >= 2)
                        {
                            // Pierwszy segment to nazwa projektu w repo
                            settings.LayoutRoot = parts[0];
                            SVNLogBridge.LogLine(
                                $"<color=green>[Paths]</color> Detected custom layout: project='{parts[0]}'");
                        }
                    }
                }
            }
            catch
            {
                // Ignoruj błędy
            }
        }

        static string Norm(string path) =>
            string.IsNullOrEmpty(path) ? "" : path.Replace("\\", "/").TrimEnd('/');

        static string Def(string v, string fallback) =>
            string.IsNullOrWhiteSpace(v) ? fallback : v.Trim().Trim('/');

        static string Join(string a, string b) => string.IsNullOrEmpty(a) ? b : $"{a}/{b}";
    }

    public class SvnPathException : Exception
    {
        public SvnPathException(string message) : base(message) { }
    }


}