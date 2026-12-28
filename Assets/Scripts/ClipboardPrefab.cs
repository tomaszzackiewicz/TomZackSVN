using System;
using System.Text;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;

namespace SVN.Core
{
    public class ClipboardPrefab : MonoBehaviour
    {
        [Header("References")]
        [SerializeField] private TextMeshProUGUI summaryText;
        [SerializeField] private Transform scrollContent;

        // Whitelist tagów TMP — goły '<.*?>' zjadał legalne znaki < >
        // w treści (np. 'a < b' w komunikatach commitów).
        private static readonly Regex RichTextTagRegex = new Regex(
            @"</?(color|size|b|i|u|s|mark|noparse|mspace|sprite|sub|sup|br|pos|font|style|a|link|width|page|indent|line-height)(\s[^>]*)?/?>",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(250));

        // UWAGA: GUIUtility.systemCopyBuffer wymaga main thread — klasa wołana
        // wyłącznie z przycisków UI (gwarancja main). Nie wołać z modułów async.
        public void Button_CopyEverythingToClipboard()
        {
            if (SVNLogBridge.IsShuttingDown) return;

            if (scrollContent == null)
            {
                LogErrorSafe("Clipboard: 'Scroll Content' is not assigned!");
                return;
            }

            StringBuilder sb = new StringBuilder();

            if (summaryText != null && !string.IsNullOrWhiteSpace(summaryText.text))
            {
                string cleanSummary = CleanRichText(summaryText.text);
                if (!string.IsNullOrEmpty(cleanSummary))
                {
                    sb.AppendLine("=== SUMMARY ===");
                    sb.AppendLine(cleanSummary);
                    sb.AppendLine("---------------------------");
                }
            }

            int fileCount = 0;
            SVNFileItem[] fileItems = scrollContent.GetComponentsInChildren<SVNFileItem>(true);

            if (fileItems.Length > 0)
            {
                for (int i = 0; i < fileItems.Length; i++)
                {
                    SVNFileItem item = fileItems[i];
                    if (item == null) continue;

                    TextMeshProUGUI tmp = item.GetComponentInChildren<TextMeshProUGUI>(true);
                    if (tmp == null || tmp == summaryText) continue;

                    string cleanLine = CleanRichText(tmp.text);
                    if (!string.IsNullOrEmpty(cleanLine))
                    {
                        sb.AppendLine(cleanLine);
                        fileCount++;
                    }
                }
            }
            else
            {
                TextMeshProUGUI[] allTexts = scrollContent.GetComponentsInChildren<TextMeshProUGUI>(true);
                for (int i = 0; i < allTexts.Length; i++)
                {
                    TextMeshProUGUI tmp = allTexts[i];
                    if (tmp == null || tmp == summaryText) continue;

                    string cleanLine = CleanRichText(tmp.text);
                    if (!string.IsNullOrEmpty(cleanLine))
                    {
                        sb.AppendLine(cleanLine);
                        fileCount++;
                    }
                }
            }

            string finalResult = sb.ToString().Trim();
            if (string.IsNullOrEmpty(finalResult)) return;

            GUIUtility.systemCopyBuffer = finalResult;
            LogLineSafe($"<color=green><b>SUCCESS!</b></color> Copied {fileCount} files to clipboard.");
        }

        private static string CleanRichText(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return string.Empty;

            string stripped;
            try
            {
                stripped = RichTextTagRegex.Replace(input, string.Empty);
            }
            catch (RegexMatchTimeoutException)
            {
                stripped = input;
            }

            return DecodeEntities(stripped).Trim();
        }

        private static string DecodeEntities(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('&') < 0)
                return text;

            return text
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&amp;", "&")
                .Replace("&quot;", "\"")
                .Replace("&#39;", "'");
        }

        private static void LogLineSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogLine(message); } catch { }
        }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogError(message); } catch { }
        }
    }
}
