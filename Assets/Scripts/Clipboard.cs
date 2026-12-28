using System;
using TMPro;
using UnityEngine;

namespace SVN.Core
{
    public class Clipboard : MonoBehaviour
    {
        [SerializeField] private TextMeshProUGUI consoleTextElement;

        public void Button_CopyCleanTextToClipboard()
        {
            if (consoleTextElement == null) return;

            consoleTextElement.ForceMeshUpdate();
            string cleanText = consoleTextElement.GetParsedText();

            if (string.IsNullOrEmpty(cleanText))
                return;

            GUIUtility.systemCopyBuffer = cleanText;
            ShowCopyFeedback();
        }

        private void ShowCopyFeedback()
        {
            if (SVNLogBridge.IsShuttingDown) return;

            try
            {
                SVNLogBridge.LogLine("Text copied!");
            }
            catch (Exception)
            {
                // Ignore logging errors during teardown.
            }
        }
    }
}
