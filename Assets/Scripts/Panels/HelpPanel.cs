using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class HelpPanel : MonoBehaviour
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    [Header("UI References")]
    [SerializeField] private TextMeshProUGUI helpText;
    [SerializeField] private TMP_InputField searchInput;
    [SerializeField] private ScrollRect helpScrollRect;

    private string fullRichText;
    private string fullPlainText;
    private string[] _richLines;
    private string[] _plainLines;
    private bool _initialized;
    private bool _isDestroyed;
    private bool _listenerAttached;

    private void Awake()
    {
        _isDestroyed = false;
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        EnsureInitialized();
        AttachSearchListener();
    }

    private void OnDisable()
    {
        DetachSearchListener();
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureInitialized();
        AttachSearchListener();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        DetachSearchListener();
        _richLines = null;
        _plainLines = null;
        fullRichText = null;
        fullPlainText = null;
    }

    private void EnsureInitialized()
    {
        if (_initialized || helpText == null)
            return;

        fullRichText = helpText.text ?? string.Empty;
        fullPlainText = StripRichTextTags(fullRichText);

        string normalizedRich = fullRichText.Replace("\r\n", "\n").Replace('\r', '\n');
        string normalizedPlain = fullPlainText.Replace("\r\n", "\n").Replace('\r', '\n');

        _richLines = normalizedRich.Split('\n');
        _plainLines = normalizedPlain.Split('\n');
        _initialized = true;
    }

    private void AttachSearchListener()
    {
        if (_listenerAttached || searchInput == null)
            return;

        searchInput.onValueChanged.AddListener(OnSearchChanged);
        _listenerAttached = true;
    }

    private void DetachSearchListener()
    {
        if (!_listenerAttached)
            return;

        if (searchInput != null)
        {
            try { searchInput.onValueChanged.RemoveListener(OnSearchChanged); }
            catch { }
        }

        _listenerAttached = false;
    }

    private void OnSearchChanged(string query)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (helpText == null)
            return;

        EnsureInitialized();
        if (_plainLines == null || _richLines == null)
            return;

        if (string.IsNullOrWhiteSpace(query))
        {
            helpText.text = fullRichText;
            ScrollToTop();
            return;
        }

        var resultLines = new List<string>();
        string escapedQuery = Regex.Escape(query);

        int count = Math.Min(_plainLines.Length, _richLines.Length);
        for (int i = 0; i < count; i++)
        {
            string plainLine = _plainLines[i];
            if (plainLine != null && plainLine.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                resultLines.Add(HighlightText(_richLines[i], escapedQuery));
            }
        }

        if (resultLines.Count == 0)
        {
            helpText.text = $"<color={SVNColors.Warning}>No results found.</color>";
        }
        else
        {
            helpText.text = string.Join("\n", resultLines);
        }

        ScrollToTop();
    }

    private static string HighlightText(string richTextLine, string escapedQuery)
    {
        if (string.IsNullOrEmpty(richTextLine) || string.IsNullOrEmpty(escapedQuery))
            return richTextLine;

        try
        {
            string pattern = $"(<[^>]+>)|({escapedQuery})";
            return Regex.Replace(
                richTextLine,
                pattern,
                match => match.Groups[1].Success
                    ? match.Value
                    : $"<mark=#FFFF00AA>{match.Value}</mark>",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                RegexTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return richTextLine;
        }
        catch
        {
            return richTextLine;
        }
    }

    private void ScrollToTop()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (helpScrollRect != null)
        {
            try
            {
                Canvas.ForceUpdateCanvases();
                helpScrollRect.verticalNormalizedPosition = 1f;
            }
            catch { }
        }
        else if (helpText != null)
        {
            try { helpText.rectTransform.anchoredPosition = Vector2.zero; }
            catch { }
        }
    }

    private static string StripRichTextTags(string richText)
    {
        if (string.IsNullOrEmpty(richText))
            return string.Empty;

        try
        {
            return Regex.Replace(
                richText,
                "<[^>]*>",
                string.Empty,
                RegexOptions.None,
                RegexTimeout);
        }
        catch
        {
            return richText;
        }
    }
}
