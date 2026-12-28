using System;
using System.Globalization;
using System.IO;

namespace SVN.Core
{
    /// <summary>
    /// Wspólne helpery ścieżek/formatowania — wcześniej logika ".svn"
    /// i formatowanie bajtów było zduplikowane w SVNBar i SVNStatus.
    /// </summary>
    public static class SvnPathUtils
    {
        private const long BytesPerKb = 1024L;
        private const long BytesPerMb = BytesPerKb * 1024L;
        private const long BytesPerGb = BytesPerMb * 1024L;
        private const long BytesPerTb = BytesPerGb * 1024L;

        /// <summary>
        /// Czy ścieżka leży wewnątrz katalogu administracyjnego SVN (.svn).
        /// Bezpieczniejsze niż Contains(".svn") — nie łapie plików typu "foo.svn".
        /// </summary>
        public static bool IsInsideSvnAdminDir(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;

            string normalized = fullPath.Trim().Replace('\\', '/');
            if (normalized.Length == 0) return false;

            if (normalized[0] != '/')
                normalized = "/" + normalized;

            int idx = 0;
            while ((idx = normalized.IndexOf("/.svn", idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int end = idx + 5;
                if (end == normalized.Length || normalized[end] == '/')
                    return true;
                idx = end;
            }

            return false;
        }

        /// <summary>
        /// Idzie w górę drzewa katalogów szukając .svn.
        /// Zwraca korzeń working copy albo null gdy ścieżka nie leży w żadnym WC.
        /// SVN 1.7+ trzyma .svn TYLKO w korzeniu — podfolder checkoutu też tu trafi.
        /// </summary>
        public static string FindWorkingCopyRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;

            try
            {
                string fullPath = Path.GetFullPath(path.Trim());
                var dir = new DirectoryInfo(fullPath);

                while (dir != null)
                {
                    if (Directory.Exists(Path.Combine(dir.FullName, ".svn")))
                        return dir.FullName;

                    dir = dir.Parent;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        public static bool IsInsideWorkingCopy(string path) =>
            FindWorkingCopyRoot(path) != null;

        public static string FormatBytes(long bytes)
        {
            if (bytes <= 0L)
                return "0 B";

            if (bytes < BytesPerKb)
                return string.Format(CultureInfo.InvariantCulture, "{0} B", bytes);

            if (bytes < BytesPerMb)
                return string.Format(CultureInfo.InvariantCulture, "{0:F2} KB", (double)bytes / BytesPerKb);

            if (bytes < BytesPerGb)
                return string.Format(CultureInfo.InvariantCulture, "{0:F2} MB", (double)bytes / BytesPerMb);

            if (bytes < BytesPerTb)
                return string.Format(CultureInfo.InvariantCulture, "{0:F2} GB", (double)bytes / BytesPerGb);

            return string.Format(CultureInfo.InvariantCulture, "{0:F2} TB", (double)bytes / BytesPerTb);
        }
    }
}
