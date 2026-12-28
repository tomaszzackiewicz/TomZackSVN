using System;
using System.Collections.Generic;

namespace SVN.Core
{
    /// <summary>
    /// Jedno źródło prawdy o nazwie projektu w tabeli:
    ///   "UrlName (folderName)" gdy nazwy się różnią,
    ///   "UrlName"              gdy identyczne lub folder pusty,
    ///   "folderName"           gdy URL pusty/nieparsowalny.
    ///
    /// Używane przez SVNLoad (auto-nazwa przy tworzeniu wpisu)
    /// oraz ProjectSelectionPanel (Reset do auto-nazwy w dialogu Rename).
    /// </summary>
    public static class SVNProjectNaming
    {
        private static readonly HashSet<string> SvnKeywords =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "trunk", "branches", "tags" };

        private static readonly char[] PathSeparators = { '/', '\\' };

        /// <summary>
        /// Nazwa z URL-a. Pomija trunk/branches/tags, ucina .git/.svn, query/fragment
        /// oraz bezpiecznie obsługuje userinfo/port dla schematów typu svn+ssh://.
        /// </summary>
        public static string FromUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;

            try
            {
                string cleaned = url.Trim();

                // Odetnij ewentualny query string lub fragment, jeśli nie jest to zwykła ścieżka
                int queryOrHash = cleaned.IndexOfAny(new[] { '?', '#' });
                if (queryOrHash >= 0)
                    cleaned = cleaned.Substring(0, queryOrHash);

                cleaned = cleaned.TrimEnd('/', '\\');
                if (cleaned.Length == 0) return string.Empty;

                // Jeśli mamy schemat (np. svn+ssh://user@host:2222/repo/trunk),
                // spróbuj wyciągnąć ścieżkę po schemacie i authority.
                string pathPart = cleaned;
                int schemeIdx = cleaned.IndexOf("://", StringComparison.Ordinal);
                if (schemeIdx >= 0)
                {
                    int pathStart = cleaned.IndexOfAny(PathSeparators, schemeIdx + 3);
                    if (pathStart < 0)
                        return string.Empty;

                    pathPart = cleaned.Substring(pathStart + 1);
                }

                string[] segments = pathPart.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) return string.Empty;

                string last = segments[segments.Length - 1].Trim();

                if (SvnKeywords.Contains(last) && segments.Length > 1)
                    last = segments[segments.Length - 2].Trim();

                if (last.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ||
                    last.EndsWith(".svn", StringComparison.OrdinalIgnoreCase))
                {
                    last = last.Substring(0, last.Length - 4);
                }

                // Bezpiecznik: jeśli w segmencie trafił port po dwukropku (np. repo:8443), utnij go
                // tylko gdy nie wygląda to na nazwę z pojedynczym ciągiem bez nazwy repo.
                int colon = last.IndexOf(':');
                if (colon > 0)
                {
                    string afterColon = last.Substring(colon + 1);
                    if (IsAllDigits(afterColon))
                        last = last.Substring(0, colon);
                }

                return last.Trim();
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>Ostatni segment ścieżki (folder roboczy).</summary>
        public static string FolderName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            string p = path.Trim();
            int end = p.Length;
            while (end > 0 && (p[end - 1] == '/' || p[end - 1] == '\\'))
                end--;

            if (end == 0) return string.Empty;

            int lastSep = -1;
            for (int i = end - 1; i >= 0; i--)
            {
                char c = p[i];
                if (c == '/' || c == '\\')
                {
                    lastSep = i;
                    break;
                }
            }

            int start = lastSep >= 0 ? lastSep + 1 : 0;
            return p.Substring(start, end - start).Trim();
        }

        /// <summary>
        /// Buduje nazwę wyświetlaną w tabeli projektów.
        /// Reguły:
        ///   - oba puste     → ""
        ///   - tylko folder  → "folder"
        ///   - tylko URL     → "UrlName"
        ///   - identyczne    → "folder"
        ///   - różne         → "UrlName (folder)"
        /// </summary>
        public static string BuildDisplayName(string url, string workingDir)
        {
            string folder = FolderName(workingDir);
            string urlName = FromUrl(url);

            if (string.IsNullOrWhiteSpace(urlName)) return folder;
            if (string.IsNullOrWhiteSpace(folder)) return urlName;
            if (string.Equals(urlName, folder, StringComparison.OrdinalIgnoreCase)) return folder;

            return $"{urlName} ({folder})";
        }

        /// <summary>
        /// Dołącza " (folderName)" do nazwy PODANEJ PRZEZ USERA. Jeśli nazwa już
        /// kończy się jakimś " (...)" — stary sufiks jest zdejmowany i wstawiany
        /// nowy (aktualny folder). Zapobiega dublowaniu "MyRepo (trunk) (trunk)"
        /// i "MyRepo (klientA) (trunk)" przy zmianie folderu.
        /// </summary>
        public static string EnsureFolderSuffix(string baseName, string workingDir)
        {
            string folder = FolderName(workingDir);
            if (string.IsNullOrWhiteSpace(folder)) return baseName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(baseName)) return folder;

            string trimmed = baseName.Trim();

            // Zdejmij ewentualny trailing " (...)" — user mógł wpisać naszą auto-nazwę
            // z poprzedniego otwarcia dialogu albo skopiować nazwę z innego projektu.
            while (trimmed.EndsWith(")", StringComparison.Ordinal))
            {
                int closeIdx = trimmed.Length - 1;
                int depth = 0;
                int openIdx = -1;

                for (int i = closeIdx; i >= 0; i--)
                {
                    char c = trimmed[i];
                    if (c == ')') depth++;
                    else if (c == '(')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            openIdx = i;
                            break;
                        }
                    }
                }

                if (openIdx > 0 && trimmed[openIdx - 1] == ' ')
                {
                    trimmed = trimmed.Substring(0, openIdx - 1).TrimEnd();
                }
                else
                {
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(trimmed)) return folder;
            if (string.Equals(trimmed, folder, StringComparison.OrdinalIgnoreCase)) return folder;

            return $"{trimmed} ({folder})";
        }

        private static bool IsAllDigits(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            for (int i = 0; i < value.Length; i++)
            {
                if (!char.IsDigit(value[i])) return false;
            }
            return true;
        }
    }
}
