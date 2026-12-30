using System;

namespace SVN.Core
{
    /// <summary>
    /// Rozdziela wyjscie svn switch miedzy UI a plik loga:
    /// - wpisy pojedynczych plikow (U/D/A/G/R i zmiany propsow) -> TYLKO plik tekstowy,
    /// - konflikty, bledy svn i etapy ("Updated to revision...", "Summary of conflicts:")
    ///   -> konsola (callback uiLog) PLUS plik.
    /// Dzieki temu panel TMP dostaje tylko to, co wazne dla uzytkownika, a pelna
    /// lista plikow jest dostepna w pliku loga.
    /// </summary>
    public static class SvnSwitchOutputRouter
    {
        // Statusy wpisu pliku w pierwszej kolumnie wyjscia svn update/switch.
        private const string FileStatusChars = "ADMRCGEU?~";

        /// <summary>
        /// Kieruje pojedyncza linie wyjscia svn.
        /// </summary>
        public static void RouteLine(string rawLine, Action<string> uiLog)
        {
            if (string.IsNullOrWhiteSpace(rawLine))
                return;

            string line = rawLine.TrimEnd('\r', '\n');

            // Linie bledow svn — zawsze dla uzytkownika.
            if (line.StartsWith("svn: E", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("svn: W", StringComparison.OrdinalIgnoreCase))
            {
                uiLog?.Invoke(line);
                SVNLogBridge.LogToFile(line, "SWITCH");
                return;
            }

            // Linie stderr z SvnRunner sa kolorowane — pokaz, nie parsuj.
            if (line.StartsWith("<", StringComparison.Ordinal))
            {
                uiLog?.Invoke(line);
                return;
            }

            int i = 0;
            while (i < line.Length && (line[i] == ' ' || line[i] == '\t')) i++;
            if (i >= line.Length)
                return;

            bool isFileEntry =
                FileStatusChars.IndexOf(line[i]) >= 0 &&
                i + 1 < line.Length &&
                (line[i + 1] == ' ' || line[i + 1] == '\t');

            if (!isFileEntry)
            {
                // Etapy i podsumowania: "Updated to revision N.",
                // "Summary of conflicts:", " Text conflicts: 1" itd.
                uiLog?.Invoke(line);
                SVNLogBridge.LogToFile(line, "SWITCH");
                return;
            }

            string path = line.Substring(i + 1).Trim();
            if (string.IsNullOrEmpty(path))
                return;

            // Konflikt na pliku — wazny, pokaz od razu.
            if (char.ToUpperInvariant(line[i]) == 'C')
                uiLog?.Invoke($"<color=#FF3D00><b>[Switch] CONFLICT: {path}</b></color>");

            // Zwykle wpisy plikow — wylacznie do pliku loga.
            SVNLogBridge.LogToFile(line, "SWITCH");
        }

        /// <summary>
        /// Kieruje caly blok wyjscia svn (z RunAsync / SwitchAsync), linia po linii.
        /// </summary>
        public static void RouteOutput(string output, Action<string> uiLog)
        {
            if (string.IsNullOrWhiteSpace(output))
                return;

            string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
                RouteLine(lines[i], uiLog);
        }
    }
}