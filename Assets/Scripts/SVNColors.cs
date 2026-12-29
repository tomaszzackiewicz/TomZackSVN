using System;
using UnityEngine;

namespace SVN.Core
{
    /// <summary>
    /// JEDYNE źródło prawdy dla kolorów statusów SVN w całym projekcie.
    ///
    /// Dim (#4A5A6E) — ciemny slate blue: wyraźny niebieski odcień, czytelny
    /// na neutralnym szarym tle, spójny z paletą (DirHex też jest granatowy).
    /// </summary>
    public static class SVNColors
    {
        // =====================================================================
        //  STATUSY SVN — hex stringi (do rich text w TMP)
        // =====================================================================
        public const string StatusModified = "#FFD700";      // M  — złoty
        public const string StatusAdded = "#5CE65C";         // A  — jasny zieleń
        public const string StatusDeleted = "#FF4444";       // D  — czerwony
        public const string StatusMissing = "#FF4444";       // !  — czerwony (spójnie z D)
        public const string StatusConflict = "#FF1493";      // C  — DeepPink
        public const string StatusUnversioned = "#1E90FF";   // ?  — Dodger Blue
        public const string StatusIgnored = "#808080";       // I  — szary
        public const string StatusReplaced = "#FFA500";      // R  — pomarańczowy
        public const string StatusObstructed = "#FF8800";    // ~  — ciemny pomarańcz
        public const string StatusLockedByMe = "#00FF00";    // K
        public const string StatusLockedByOther = "#FF4444"; // O
        public const string StatusDefault = "#FFFFFF";

        // =====================================================================
        //  KOLORY UI
        // =====================================================================
        public const string Header = "#4FC3F7";          // etykiety "User:", "Branch:"
        public const string Success = "#66FF66";
        public const string Warning = "#FFAA00";
        public const string Error = "#FF5555";
        public const string Info = "#E6E6E6";
        public const string Dim = "#4A5A6E";             // ciemny slate blue
        public const string Accent = "#FFD700";
        public const string Metadata = "#A8C8E8";

        // =====================================================================
        //  STATUSY — Unity Color
        // =====================================================================
        public static readonly Color StatusModifiedColor = new Color(1f, 0.843f, 0f, 1f);
        public static readonly Color StatusAddedColor = new Color(0.361f, 0.902f, 0.361f, 1f);
        public static readonly Color StatusDeletedColor = new Color(1f, 0.267f, 0.267f, 1f);
        public static readonly Color StatusMissingColor = StatusDeletedColor;
        public static readonly Color StatusConflictColor = new Color(1f, 0.0784f, 0.5765f, 1f);   // #FF1493
        public static readonly Color StatusUnversionedColor = new Color(0.118f, 0.565f, 1f, 1f);
        public static readonly Color StatusIgnoredColor = new Color(0.502f, 0.502f, 0.502f, 1f);     // #808080
        public static readonly Color StatusReplacedColor = new Color(1f, 0.65f, 0f, 1f);
        public static readonly Color StatusObstructedColor = new Color(1f, 0.533f, 0f, 1f);        // #FF8800
        public static readonly Color StatusLockedByMeColor = Color.green;
        public static readonly Color StatusLockedByOtherColor = StatusDeletedColor;
        public static readonly Color StatusDefaultColor = Color.white;

        // =====================================================================
        //  TŁO WIERSZY
        // =====================================================================
        public static readonly Color RowBgModified = new Color(1f, 0.85f, 0f, 0.08f);
        public static readonly Color RowBgAdded = new Color(0.361f, 0.902f, 0.361f, 0.08f);
        public static readonly Color RowBgUnversioned = new Color(0.118f, 0.565f, 1f, 0.08f);
        public static readonly Color RowBgDeleted = new Color(1f, 0.2f, 0.2f, 0.08f);
        public static readonly Color RowBgConflict = new Color(1f, 0.0784f, 0.5765f, 0.10f);
        public static readonly Color RowBgIgnored = new Color(0.3f, 0.3f, 0.3f, 0.05f);
        public static readonly Color RowBgDefault = new Color(0f, 0f, 0f, 0f);

        // =====================================================================
        //  NAZWY PLIKÓW / FOLDERÓW
        // =====================================================================
        public static readonly Color DirNameColor = new Color(0f, 0f, 0.502f, 1f); // #000080
        public static readonly Color FileNameColor = new Color(0f, 0f, 1f, 1f);    // #0000FF
        public const string DirHex = "#000080";
        public const string FileHex = "#0000FF";

        // =====================================================================
        //  HELPERY
        // =====================================================================

        public static string GetStatusHex(string status)
        {
            switch (NormalizeCode(status))
            {
                case "M": return StatusModified;
                case "A": return StatusAdded;
                case "D": return StatusDeleted;
                case "!": return StatusMissing;
                case "C": return StatusConflict;
                case "?": return StatusUnversioned;
                case "I": return StatusIgnored;
                case "R": return StatusReplaced;
                case "~": return StatusObstructed;
                case "K": return StatusLockedByMe;
                case "O": return StatusLockedByOther;
                default: return StatusDefault;
            }
        }

        public static Color GetStatusColor(string status)
        {
            switch (NormalizeCode(status))
            {
                case "M": return StatusModifiedColor;
                case "A": return StatusAddedColor;
                case "D": return StatusDeletedColor;
                case "!": return StatusMissingColor;
                case "C": return StatusConflictColor;
                case "?": return StatusUnversionedColor;
                case "I": return StatusIgnoredColor;
                case "R": return StatusReplacedColor;
                case "~": return StatusObstructedColor;
                case "K": return StatusLockedByMeColor;
                case "O": return StatusLockedByOtherColor;
                default: return StatusDefaultColor;
            }
        }

        public static Color GetRowBackgroundColor(string status)
        {
            switch (NormalizeCode(status))
            {
                case "M": return RowBgModified;
                case "A": return RowBgAdded;
                case "?": return RowBgUnversioned;
                case "D":
                case "!": return RowBgDeleted;
                case "C": return RowBgConflict;
                case "I": return RowBgIgnored;
                default: return RowBgDefault;
            }
        }

        public static string GetStatusIcon(string status)
        {
            switch (NormalizeCode(status))
            {
                case "M": return $"<color={StatusModified}><b>[M]</b></color>";
                case "A": return $"<color={StatusAdded}><b>[A]</b></color>";
                case "I": return $"<color={StatusIgnored}>[I]</color>";
                case "?": return $"<color={StatusUnversioned}><b>[?]</b></color>";
                case "C": return $"<color={StatusConflict}><b>[C]</b></color>";
                case "!": return $"<color={StatusMissing}><b>[!]</b></color>";
                case "D": return $"<color={StatusDeleted}><b>[D]</b></color>";
                case "R": return $"<color={StatusReplaced}><b>[R]</b></color>";
                case "~": return $"<color={StatusObstructed}><b>[~]</b></color>";
                default: return $"<color={Dim}>[ ]</color>";
            }
        }

        public static string GetActionLetterHex(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return StatusDefault;

            string trimmed = action.Trim();
            if (trimmed.Equals("Sending", StringComparison.OrdinalIgnoreCase)) return StatusModified;
            if (trimmed.Equals("Adding", StringComparison.OrdinalIgnoreCase)) return StatusAdded;
            if (trimmed.Equals("Deleting", StringComparison.OrdinalIgnoreCase)) return StatusDeleted;
            if (trimmed.Equals("Replacing", StringComparison.OrdinalIgnoreCase)) return StatusReplaced;

            return GetStatusHex(trimmed);
        }

        public static string Colorize(string text, string status)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            return $"<color={GetStatusHex(status)}>{text}</color>";
        }

        public static bool TryParseHexColor(string hex, out Color color)
        {
            color = StatusDefaultColor;
            if (string.IsNullOrWhiteSpace(hex))
                return false;

            string normalized = hex.Trim();
            if (!normalized.StartsWith("#", StringComparison.Ordinal))
                normalized = "#" + normalized;

            return ColorUtility.TryParseHtmlString(normalized, out color);
        }

        private static string NormalizeCode(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            return value.Trim().ToUpperInvariant();
        }
    }
}
