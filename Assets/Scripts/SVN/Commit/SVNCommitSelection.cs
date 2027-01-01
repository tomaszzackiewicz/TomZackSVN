using System;
using System.Collections.Generic;
using static SVN.Core.SVNCommitPathHelpers;

namespace SVN.Core
{
    public static class SVNCommitSelection
    {
        // Statusy folderu-rodzica, ktory musi wejsc do commita razem z dzieckiem:
        // ? unversioned (trzeba add), ! missing, A added, D deleted, R replaced.
        private const string ParentInjectStatuses = "?!ADR";

        public static List<SvnTreeElement> GetLeafSelection(List<SvnTreeElement> selected)
        {
            if (selected == null || selected.Count == 0)
                return new List<SvnTreeElement>();

            var normalized = new List<(SvnTreeElement El, string Norm)>(selected.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var e in selected)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.FullPath)) continue;
                string norm = NormalizeForCompare(e.FullPath);
                if (string.IsNullOrEmpty(norm)) continue;
                if (!seen.Add(norm)) continue; // duplikat tej samej sciezki
                normalized.Add((e, norm));
            }

            if (normalized.Count == 0)
                return new List<SvnTreeElement>();

            // Zaznaczamy przodkow majacych zaznaczonego potomka, idac od kazdej
            // sciezki w gore. Poprzednia wersja skanowala posortowana liste i
            // przerywala na pierwszym nie-potomku, wiec rodzenstwo typu
            // "Assets-Backup" sortujace sie przed "Assets/file" ('-' < '/')
            // ukrywalo potomka i przodek zostawal w selekcji razem z nim.
            var selectedNorms = new HashSet<string>(seen, StringComparer.OrdinalIgnoreCase);
            var hasSelectedDescendant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (_, norm) in normalized)
            {
                string current = norm;
                while (true)
                {
                    int idx = current.LastIndexOf('/');
                    if (idx <= 0) break;
                    current = current.Substring(0, idx);
                    if (current.Length == 0) break;
                    if (selectedNorms.Contains(current))
                        hasSelectedDescendant.Add(current);
                    if (current.EndsWith(":", StringComparison.Ordinal)) break;
                }
            }

            normalized.Sort((a, b) => string.Compare(a.Norm, b.Norm, StringComparison.OrdinalIgnoreCase));

            var result = new List<SvnTreeElement>(normalized.Count);
            foreach (var (el, norm) in normalized)
            {
                bool isRoot = string.Equals(norm, ".svn-root", StringComparison.OrdinalIgnoreCase) ||
                              norm == ".";
                if (isRoot || !hasSelectedDescendant.Contains(norm))
                    result.Add(el);
            }

            return result;
        }

        public static List<string> InjectMissingParentPaths(HashSet<string> selectedPaths, List<SvnTreeElement> allElements)
        {
            var result = new List<string>();
            var resultSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (selectedPaths != null)
            {
                foreach (string path in selectedPaths)
                {
                    string normalized = NormalizeSelectedPath(path);
                    if (normalized == null) continue;
                    if (resultSet.Add(normalized))
                        result.Add(normalized);
                }
            }

            if (result.Count == 0 || allElements == null || allElements.Count == 0)
                return SortByDepth(result);

            var elementDict = new Dictionary<string, SvnTreeElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in allElements)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.FullPath)) continue;
                string key = NormalizeForCompare(e.FullPath);
                if (string.IsNullOrEmpty(key)) continue;

                // Przy duplikacie sciezki wygrywa folder: to on moze byc rodzicem.
                if (!elementDict.TryGetValue(key, out var existing) ||
                    (existing != null && !existing.IsFolder && e.IsFolder))
                {
                    elementDict[key] = e;
                }
            }

            // Migawka: dopisani rodzice nie sa ponownie skanowani jako dzieci.
            var selectedSnapshot = new List<string>(result);
            foreach (string path in selectedSnapshot)
            {
                foreach (string parent in GetParentPaths(path))
                {
                    if (resultSet.Contains(parent)) continue;
                    if (!elementDict.TryGetValue(parent, out var parentEl)) continue;
                    if (!parentEl.IsFolder) continue;
                    if (!StatusIn(parentEl.Status, ParentInjectStatuses)) continue;

                    result.Add(parent);
                    resultSet.Add(parent);
                }
            }

            return SortByDepth(result);
        }

        private static string NormalizeSelectedPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            string trimmed = path.Trim();
            if (trimmed == ".svn-root" || trimmed == ".")
                return trimmed;

            string slashPath = trimmed.Replace('\\', '/');
            if (slashPath == ".." || slashPath.StartsWith("../", StringComparison.Ordinal))
                return null;

            // Target wzgledny normalizujemy segmentami; absolutny zostaje
            // w postaci porownywalnej, zeby rodzice tez byli absolutni.
            return NormalizeRelativeTarget(trimmed) ?? NormalizeForCompare(trimmed);
        }

        private static List<string> GetParentPaths(string path)
        {
            var parents = new List<string>();
            string current = path;

            while (true)
            {
                int idx = current.LastIndexOf('/');
                if (idx <= 0) break;
                current = current.Substring(0, idx);
                if (current.Length == 0) break;
                parents.Add(current);
                if (current.EndsWith(":", StringComparison.Ordinal)) break;
            }

            parents.Reverse();
            return parents;
        }

        private static List<string> SortByDepth(List<string> paths)
        {
            // Rodzice przed dziecmi, deterministycznie niezaleznie od kolejnosci
            // enumeracji HashSeta selekcji.
            paths.Sort((a, b) =>
            {
                int depthCompare = CountSlashes(a).CompareTo(CountSlashes(b));
                return depthCompare != 0
                    ? depthCompare
                    : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            });
            return paths;
        }

        private static int CountSlashes(string path)
        {
            int count = 0;
            foreach (char c in path)
                if (c == '/') count++;
            return count;
        }
    }
}
