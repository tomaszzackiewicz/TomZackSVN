
using System;
using UnityEngine;

namespace SVN.Core
{
    /// <summary>
    /// Single source of truth for all SVN project colors.
    /// </summary>
    public static class SVNColors
    {
        // =====================================================================
        // SVN STATUS COLORS — HEX
        // =====================================================================

        public const string StatusModified = "#FFD700";
        public const string StatusAdded = "#5CE65C";
        public const string StatusDeleted = "#B71C1C";
        public const string StatusMissing = "#FF4444";
        public const string StatusConflict = "#FF1493";
        public const string StatusUnversioned = "#1E90FF";
        public const string StatusIgnored = "#808080";
        public const string StatusReplaced = "#FFA500";
        public const string StatusObstructed = "#FF8800";
        public const string StatusUpdated = "#4FC3F7";
        public const string StatusMerged = "#54FFCC";
        public const string StatusExisted = "#FFAA00";
        public const string StatusLockedByMe = "#00FF00";
        public const string StatusLockedByOther = "#FF4444";
        public const string StatusDefault = "#FFFFFF";

        // =====================================================================
        // GENERAL UI COLORS
        // =====================================================================

        public const string Header = "#000080";
        public const string Success = "#66FF66";
        public const string Warning = "#FFAA00";
        public const string Error = "#991B1B";
        public const string Info = "#E6E6E6";
        public const string Dim = "#4A5A6E";
        public const string Accent = "#FFD700";
        public const string Metadata = "#1F3B5B";

        // =====================================================================
        // LOG COLORS — CONSOLE
        // =====================================================================

        public const string LogInfo = "#1F3B5B";
        public const string LogSuccess = "#01FF09";
        public const string LogWarning = "#FFEB3B";
        public const string LogError = "#991B1B";
        public const string LogAlert = "#FF5555";

        // =====================================================================
        // SVN STATUS BAR COLORS
        // =====================================================================

        public const string BarNormal = "#4CA74C";
        public const string BarRefreshing = "#4FC3F7";
        public const string BarUpdating = "#FFD700";
        public const string BarInterrupted = "#FF8C00";
        public const string BarOutdated = "#FF5555";
        public const string BarBroken = "#000000";
        public const string BarProject = "#FFA500";
        public const string BarHeader = "#4FC3F7";

        // =====================================================================
        // DIFF COLORS
        // =====================================================================

        public const string DiffAdded = "#55FF55";
        public const string DiffModified = "#FFFF55";
        public const string DiffDeleted = "#FF9900";

        // =====================================================================
        // STATUS COLORS — UNITY COLOR
        // Generated directly from HEX definitions.
        // =====================================================================

        public static readonly Color StatusModifiedColor =
            ParseColor(StatusModified, Color.white);

        public static readonly Color StatusAddedColor =
            ParseColor(StatusAdded, Color.white);

        public static readonly Color StatusDeletedColor =
            ParseColor(StatusDeleted, Color.white);

        public static readonly Color StatusMissingColor =
            StatusDeletedColor;

        public static readonly Color StatusConflictColor =
            ParseColor(StatusConflict, Color.white);

        public static readonly Color StatusUnversionedColor =
            ParseColor(StatusUnversioned, Color.white);

        public static readonly Color StatusIgnoredColor =
            ParseColor(StatusIgnored, Color.white);

        public static readonly Color StatusReplacedColor =
            ParseColor(StatusReplaced, Color.white);

        public static readonly Color StatusObstructedColor =
            ParseColor(StatusObstructed, Color.white);

        public static readonly Color StatusUpdatedColor =
            ParseColor(StatusUpdated, Color.white);

        public static readonly Color StatusMergedColor =
            ParseColor(StatusMerged, Color.white);

        public static readonly Color StatusExistedColor =
            ParseColor(StatusExisted, Color.white);

        public static readonly Color StatusLockedByMeColor =
            ParseColor(StatusLockedByMe, Color.white);

        public static readonly Color StatusLockedByOtherColor =
            StatusDeletedColor;

        public static readonly Color StatusDefaultColor =
            ParseColor(StatusDefault, Color.white);

        // =====================================================================
        // ROW BACKGROUND COLORS
        // =====================================================================

        public static readonly Color RowBgModified =
            new Color(1f, 0.85f, 0f, 0.08f);

        public static readonly Color RowBgAdded =
            new Color(0.361f, 0.902f, 0.361f, 0.08f);

        public static readonly Color RowBgUnversioned =
            new Color(0.118f, 0.565f, 1f, 0.08f);

        public static readonly Color RowBgDeleted =
            new Color(1f, 0.2f, 0.2f, 0.08f);

        public static readonly Color RowBgConflict =
            new Color(1f, 0.0784f, 0.5765f, 0.10f);

        public static readonly Color RowBgIgnored =
            new Color(0.3f, 0.3f, 0.3f, 0.05f);

        public static readonly Color RowBgDefault =
            new Color(0f, 0f, 0f, 0f);

        // =====================================================================
        // FILE AND DIRECTORY COLORS
        // =====================================================================

        public const string DirHex = "#000080";
        public const string FileHex = "#0000FF";

        public static readonly Color DirNameColor =
            ParseColor(DirHex, Color.white);

        public static readonly Color FileNameColor =
            ParseColor(FileHex, Color.white);

        // =====================================================================
        // HELPERS
        // =====================================================================

        private static Color ParseColor(string hex, Color fallback)
        {
            if (string.IsNullOrWhiteSpace(hex))
                return fallback;

            string normalized = hex.Trim();

            if (!normalized.StartsWith("#", StringComparison.Ordinal))
                normalized = "#" + normalized;

            return ColorUtility.TryParseHtmlString(normalized, out Color color)
                ? color
                : fallback;
        }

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
                case "U": return StatusUpdated;
                case "G": return StatusMerged;
                case "E": return StatusExisted;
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
                case "U": return StatusUpdatedColor;
                case "G": return StatusMergedColor;
                case "E": return StatusExistedColor;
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
                case "!":
                    return RowBgDeleted;

                case "C": return RowBgConflict;
                case "I": return RowBgIgnored;

                default:
                    return RowBgDefault;
            }
        }

        public static string GetStatusIcon(string status)
        {
            switch (NormalizeCode(status))
            {
                case "M":
                    return $"<color={StatusModified}><b>[M]</b></color>";

                case "A":
                    return $"<color={StatusAdded}><b>[A]</b></color>";

                case "I":
                    return $"<color={StatusIgnored}>[I]</color>";

                case "?":
                    return $"<color={StatusUnversioned}><b>[?]</b></color>";

                case "C":
                    return $"<color={StatusConflict}><b>[C]</b></color>";

                case "!":
                    return $"<color={StatusMissing}><b>[!]</b></color>";

                case "D":
                    return $"<color={StatusDeleted}><b>[D]</b></color>";

                case "R":
                    return $"<color={StatusReplaced}><b>[R]</b></color>";

                case "~":
                    return $"<color={StatusObstructed}><b>[~]</b></color>";

                case "K":
                    return $"<color={StatusLockedByMe}><b>[K]</b></color>";

                case "O":
                    return $"<color={StatusLockedByOther}><b>[O]</b></color>";

                case "U":
                    return $"<color={StatusUpdated}><b>[U]</b></color>";

                case "G":
                    return $"<color={StatusMerged}><b>[G]</b></color>";

                case "E":
                    return $"<color={StatusExisted}><b>[E]</b></color>";

                default:
                    return $"<color={Dim}>[ ]</color>";
            }
        }

        public static string GetActionLetterHex(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
                return StatusDefault;

            string trimmed = action.Trim();

            if (trimmed.Equals("Sending", StringComparison.OrdinalIgnoreCase))
                return StatusModified;

            if (trimmed.Equals("Adding", StringComparison.OrdinalIgnoreCase))
                return StatusAdded;

            if (trimmed.Equals("Deleting", StringComparison.OrdinalIgnoreCase))
                return StatusDeleted;

            if (trimmed.Equals("Replacing", StringComparison.OrdinalIgnoreCase))
                return StatusReplaced;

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
