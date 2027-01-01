using System;
using UnityEngine;

namespace SVN.Core
{
    public static class SVNUpdateMarkerStore
    {
        private static string Key(string workingDir)
        {
            string norm = (workingDir ?? string.Empty).Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            return "SVN_UpdateMarker_" + norm;
        }

        private static string ReadRaw(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return string.Empty;
            try { return PlayerPrefs.GetString(Key(workingDir), string.Empty); }
            catch { return string.Empty; }
        }

        public static void MarkRunning(string workingDir, string preRev)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return;

            try
            {
                PlayerPrefs.SetString(Key(workingDir), "running|" + (preRev ?? string.Empty));
                PlayerPrefs.Save();
            }
            catch { }
        }

        public static void MarkInterrupted(string workingDir, string reason, string fallbackPreRev)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return;

            try
            {
                string preRev = GetPreRev(workingDir);
                if (string.IsNullOrEmpty(preRev))
                    preRev = fallbackPreRev ?? string.Empty;

                string payload = "interrupted|" + DateTime.UtcNow.ToString("o") + "|" +
                                 (reason ?? string.Empty) + "|" + preRev;

                PlayerPrefs.SetString(Key(workingDir), payload);
                PlayerPrefs.Save();
            }
            catch { }
        }

        public static void Clear(string workingDir)
        {
            if (string.IsNullOrWhiteSpace(workingDir)) return;

            try
            {
                PlayerPrefs.DeleteKey(Key(workingDir));
                PlayerPrefs.Save();
            }
            catch { }
        }

        public static string GetReason(string workingDir)
        {
            string raw = ReadRaw(workingDir);
            if (string.IsNullOrEmpty(raw)) return null;

            if (raw.StartsWith("running|", StringComparison.Ordinal))
                return "Previous session was interrupted during update.";

            if (raw.StartsWith("interrupted|", StringComparison.Ordinal))
            {
                string[] parts = raw.Split(new[] { '|' }, 4);
                string reason = parts.Length >= 3 ? parts[2] : string.Empty;
                return string.IsNullOrWhiteSpace(reason)
                    ? "Previous update was interrupted."
                    : reason;
            }

            return null;
        }

        public static string GetPreRev(string workingDir)
        {
            string raw = ReadRaw(workingDir);
            if (string.IsNullOrEmpty(raw)) return null;

            if (raw.StartsWith("running|", StringComparison.Ordinal))
                return raw.Substring("running|".Length);

            if (raw.StartsWith("interrupted|", StringComparison.Ordinal))
            {
                string[] parts = raw.Split(new[] { '|' }, 4);
                return parts.Length >= 4 ? parts[3] : null;
            }

            return null;
        }
    }
}