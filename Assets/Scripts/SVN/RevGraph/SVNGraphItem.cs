using SVN.Core;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;

public class SVNGraphItem : MonoBehaviour, IPointerClickHandler, IPointerEnterHandler, IPointerExitHandler
{
    [Header("UI References")]
    public TextMeshProUGUI graphVisualText;
    public TextMeshProUGUI revisionText;
    public TextMeshProUGUI authorText;
    public TextMeshProUGUI messageText;
    public TextMeshProUGUI branchNameText;
    public TextMeshProUGUI dateText;
    public TextMeshProUGUI contextInfoText;
    public TextMeshProUGUI filesSummaryText;

    [Header("Scrollable File List")]
    public GameObject filesContainer;
    public Transform scrollContent;
    public TextMeshProUGUI summaryText;
    public GameObject fileButtonPrefab;
    public TMP_InputField fileFilterInput;

    [Header("Edit Message")]
    public Button editMessageButton;

    [Header("Selection")]
    public Image backgroundImage;
    public Color normalColor = new Color(0.12f, 0.12f, 0.14f, 1f);
    public Color selectedColor = new Color(0.22f, 0.32f, 0.48f, 1f);
    public Color hoverColor = new Color(0.18f, 0.18f, 0.22f, 1f);

    private List<string> changedPaths = new List<string>();
    private long revisionNumber;
    private bool isExpanded;
    private bool isSelected;
    private bool isHovered;
    private bool _fullDetailsLoaded = false;
    private SVNManager svnManager;
    private Coroutine _fileBuildCoroutine;

    private string rawAuthor = "";
    private string rawBranchName = "";
    private string rawMessage = "";
    private string rawDisplayMessage = "";
    private string rawRevisionStr = "";
    private string rawDate = "";
    private string currentFilter;
    private string branchHexColor = "#FFFFFF";
    private string rawContextLabel = "";
    private bool isBranchPoint;
    private NodeType nodeType;
    private DateTime commitDateUtc;

    private SVNRevisionNode _originalNode;
    private GraphData.NodeInfo _originalDetails;

    public Action<float> OnHeightChanged;

    private static readonly Regex HtmlStripRegex = new Regex("<.*?>", RegexOptions.Compiled);
    private static readonly Regex ColorExtractRegex = new Regex("<color=([^>]+)>", RegexOptions.Compiled);

    private readonly StringBuilder Sb = new StringBuilder(256);

    private readonly Dictionary<char, List<string>> fileGroups = new Dictionary<char, List<string>>(5)
    {
        ['A'] = new List<string>(16),
        ['M'] = new List<string>(16),
        ['D'] = new List<string>(16),
        ['R'] = new List<string>(4),
        ['?'] = new List<string>(8)
    };

    private readonly List<SVNFileItem> itemPool = new List<SVNFileItem>(32);

    public string GetBranchName() => rawBranchName;
    public string GetMessage() => rawMessage;
    public string GetAuthor() => rawAuthor;
    public long GetRevision() => revisionNumber;
    public List<string> GetChangedPaths() => changedPaths;
    public string GetDate() => rawDate;
    public bool IsSelected => isSelected;
    public bool IsExpanded => isExpanded;
    public bool HasFullDetailsLoaded => _fullDetailsLoaded;

    private void Awake()
    {
        if (editMessageButton != null)
            editMessageButton.onClick.AddListener(OnEditMessageClicked);

        if (fileFilterInput != null)
            fileFilterInput.onValueChanged.AddListener(OnFileFilterChanged);

        ConfigureScrollContentLayout();
    }

    private void OnDestroy()
    {
        if (editMessageButton != null)
            editMessageButton.onClick.RemoveListener(OnEditMessageClicked);
        if (fileFilterInput != null)
            fileFilterInput.onValueChanged.RemoveListener(OnFileFilterChanged);
    }

    private void OnDisable()
    {
        _fileBuildCoroutine = null;
        isHovered = false;
        UpdateBackground();
    }

    private void OnFileFilterChanged(string _)
    {
        if (isExpanded) RebuildFilesAsync();
    }

    private void ConfigureScrollContentLayout()
    {
        if (scrollContent == null) return;

        var lg = scrollContent.GetComponent<VerticalLayoutGroup>();
        if (lg == null) lg = scrollContent.gameObject.AddComponent<VerticalLayoutGroup>();
        lg.childAlignment = TextAnchor.UpperLeft;
        lg.childControlWidth = true;
        lg.childControlHeight = true;
        lg.childForceExpandWidth = true;
        lg.childForceExpandHeight = false;

        var csf = scrollContent.GetComponent<ContentSizeFitter>();
        if (csf == null) csf = scrollContent.gameObject.AddComponent<ContentSizeFitter>();
        csf.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
    }

    public void Setup(string graphUnused, SVNRevisionNode node, string branchName, string hexColor, SVNManager mgr,
                      string contextLabel = "", NodeType nodeType = NodeType.Unknown, bool isBranchPoint = false,
                      GraphData.NodeInfo details = default, bool loadFullDetails = false)
    {
        StopFileBuild();
        isExpanded = false;
        isSelected = false;
        isHovered = false;
        currentFilter = null;
        _fullDetailsLoaded = false;
        ClearFiles();
        if (filesContainer != null) filesContainer.SetActive(false);
        if (fileFilterInput != null) fileFilterInput.SetTextWithoutNotify(string.Empty);
        if (summaryText != null) summaryText.text = string.Empty;

        svnManager = mgr;
        revisionNumber = node?.Revision ?? 0;
        branchHexColor = string.IsNullOrEmpty(hexColor) ? "#FFFFFF" : hexColor;
        changedPaths = node?.ChangedPaths ?? new List<string>();
        rawContextLabel = contextLabel ?? "";
        this.isBranchPoint = isBranchPoint;
        this.nodeType = nodeType;
        rawAuthor = string.IsNullOrEmpty(node?.Author) ? "Unknown" : node.Author;
        rawBranchName = string.IsNullOrEmpty(branchName) ? "trunk" : branchName;
        rawRevisionStr = "r" + revisionNumber.ToString(CultureInfo.InvariantCulture);
        rawMessage = node?.Message ?? "";
        rawDisplayMessage = FirstLine(rawMessage);

        rawDate = FormatDate(node?.Date);

        _originalNode = node;
        _originalDetails = details;

        if (editMessageButton != null)
        {
            string currentUser = mgr != null ? mgr.CurrentUserName : null;
            bool isOwnCommit = !string.IsNullOrEmpty(currentUser) &&
                               currentUser != "Unknown" &&
                               string.Equals(currentUser, node?.Author, StringComparison.OrdinalIgnoreCase);
            editMessageButton.interactable = isOwnCommit;
        }

        // 1. Symbol grafu
        if (graphVisualText != null)
        {
            graphVisualText.gameObject.SetActive(true);
            if (!string.IsNullOrEmpty(details.MergeSource))
                graphVisualText.text = "<color=#FF88FF>◉</color>";
            else if (isBranchPoint)
                graphVisualText.text = "<color=#55FF55>▣</color>";
            else if (nodeType == NodeType.Trunk)
                graphVisualText.text = "<color=#3B82F6>■</color>";
            else if (nodeType == NodeType.Tag)
                graphVisualText.text = "<color=" + branchHexColor + ">◆</color>";
            else if (details.HasMergeInfoChange)
                graphVisualText.text = "<color=#FFAA00>⚡</color>";
            else
                graphVisualText.text = "<color=" + branchHexColor + ">●</color>";
        }

        // 2. Nazwa gałęzi - badge
        if (branchNameText != null)
        {
            branchNameText.text = $"<mark={branchHexColor}66><color=#FFFFFF><b>[ {EscapeTmp(rawBranchName)} ]</b></color></mark>";
        }

        // 3. Podstawowe teksty
        if (revisionText != null) revisionText.text = "<color=white><b>" + rawRevisionStr + "</b></color>";
        if (authorText != null) authorText.text = "<color=#FFFFFF>" + EscapeTmp(rawAuthor) + "</color>";
        if (messageText != null) messageText.text = "<color=#FFFFFF>" + EscapeTmp(rawDisplayMessage) + "</color>";
        if (dateText != null) dateText.text = "<color=#CCCCCC>" + EscapeTmp(rawDate) + "</color>";

        // 4. Context label - ZAWSZE WIDOCZNE (stały rozmiar pola)
        if (contextInfoText != null)
        {
            contextInfoText.gameObject.SetActive(true);
            contextInfoText.text = !string.IsNullOrEmpty(rawContextLabel)
                ? BuildSmartContextLabel(rawContextLabel)
                : "";
        }

        // 5. Files summary (lazy loading)
        if (filesSummaryText != null)
        {
            if (loadFullDetails)
            {
                string summary = BuildFilesSummary(details);
                filesSummaryText.gameObject.SetActive(summary.Length > 0);
                filesSummaryText.text = summary;
            }
            else
            {
                filesSummaryText.gameObject.SetActive(false);
                filesSummaryText.text = string.Empty;
            }
        }

        UpdateBackground();

        if (loadFullDetails)
        {
            _fullDetailsLoaded = true;
        }
    }

    public void LoadFullDetails()
    {
        if (_fullDetailsLoaded) return;
        _fullDetailsLoaded = true;

        if (filesSummaryText != null)
        {
            string summary = BuildFilesSummary(_originalDetails);
            filesSummaryText.gameObject.SetActive(summary.Length > 0);
            filesSummaryText.text = summary;
        }
    }

    private string BuildFilesSummary(GraphData.NodeInfo details)
    {
        if (details.AddedCount == 0 && details.ModifiedCount == 0 && details.DeletedCount == 0)
            return string.Empty;

        Sb.Clear();
        Sb.Append("<size=85%>");
        if (details.AddedCount > 0)
            Sb.Append("<color=#55FF55>+</color><color=#FFFFFF>").Append(details.AddedCount).Append("</color> ");
        if (details.ModifiedCount > 0)
            Sb.Append("<color=#FFFF55>~</color><color=#FFFFFF>").Append(details.ModifiedCount).Append("</color> ");
        if (details.DeletedCount > 0)
            Sb.Append("<color=#FF9900>-</color><color=#FFFFFF>").Append(details.DeletedCount).Append("</color>");
        Sb.Append("</size>");
        return Sb.ToString();
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int nl = text.IndexOf('\n');
        if (nl < 0) return text.Trim();
        string first = text.Substring(0, nl).Trim();
        return text.Length > nl + 1 ? first + " …" : first;
    }

    private string FormatDate(string date)
    {
        if (string.IsNullOrEmpty(date)) return "";

        if (DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var dto))
        {
            commitDateUtc = dto.UtcDateTime;
        }
        else if (DateTime.TryParse(date, CultureInfo.InvariantCulture,
                     DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt))
        {
            commitDateUtc = dt;
        }
        else
        {
            return date;
        }

        Sb.Clear();
        FormatRelativeTime(commitDateUtc, Sb);
        Sb.Append(" • ").Append(commitDateUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        return Sb.ToString();
    }

    private void FormatRelativeTime(DateTime utc, StringBuilder builder)
    {
        var span = DateTime.UtcNow - utc;

        if (span.TotalMinutes < 1) builder.Append("just now");
        else if (span.TotalMinutes < 60) AppendUnit(builder, (int)span.TotalMinutes, "min");
        else if (span.TotalHours < 24) AppendUnit(builder, (int)span.TotalHours, "hour");
        else if (span.TotalDays < 7) AppendUnit(builder, (int)span.TotalDays, "day");
        else if (span.TotalDays < 30) AppendUnit(builder, (int)(span.TotalDays / 7), "week");
        else if (span.TotalDays < 365) AppendUnit(builder, (int)(span.TotalDays / 30), "month");
        else builder.Append(utc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static void AppendUnit(StringBuilder builder, int value, string unit)
    {
        builder.Append(value).Append(' ').Append(unit);
        if (value != 1 && unit != "min") builder.Append('s');
        builder.Append(" ago");
    }

    private string BuildSmartContextLabel(string contextLabel, string filter = null)
    {
        if (string.IsNullOrEmpty(contextLabel)) return string.Empty;

        string plain = HtmlStripRegex.Replace(contextLabel, "").Trim();

        if (!string.IsNullOrEmpty(filter) &&
            plain.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return "<size=85%><i>" + GetMarkedText(plain, filter) + "</i></size>";
        }

        if (plain.Length <= 50)
            return contextLabel;

        string color = "#BBBBBB";
        var colorMatch = ColorExtractRegex.Match(contextLabel);
        if (colorMatch.Success) color = colorMatch.Groups[1].Value;

        int revIndex = plain.LastIndexOf(" r", StringComparison.Ordinal);
        string truncated;
        if (revIndex > 10)
        {
            string prefix = plain.Substring(0, revIndex).Trim();
            if (prefix.Length > 25) prefix = prefix.Substring(0, 22) + "...";
            truncated = prefix + plain.Substring(revIndex);
        }
        else
        {
            truncated = plain.Substring(0, 47) + "...";
        }

        return "<color=" + color + "><size=85%><i>" + EscapeTmp(truncated) + "</i></size></color>";
    }

    public void SetSelected(bool selected)
    {
        isSelected = selected;
        UpdateBackground();
    }

    public void OnPointerEnter(PointerEventData eventData)
    {
        isHovered = true;
        UpdateBackground();
    }

    public void OnPointerExit(PointerEventData eventData)
    {
        isHovered = false;
        UpdateBackground();
    }

    private void UpdateBackground()
    {
        if (backgroundImage == null) return;
        backgroundImage.color = isSelected ? selectedColor
                              : isHovered ? hoverColor
                              : normalColor;
    }

    public void OnPointerClick(PointerEventData eventData)
    {
        var hitGo = eventData.pointerCurrentRaycast.gameObject;
        if (hitGo == null) return;
        if (hitGo != gameObject && !hitGo.transform.IsChildOf(transform))
            return;

        if (eventData.button == PointerEventData.InputButton.Left)
        {
            if (eventData.clickCount >= 2)
            {
                SetExpanded(!isExpanded);
            }
            else
            {
                if (!_fullDetailsLoaded)
                {
                    LoadFullDetails();
                }

                bool multi = false;
                try
                {
                    multi = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                }
                catch (InvalidOperationException) { }

                var panel = GetComponentInParent<RevGraphPanel>();
                if (panel != null)
                    panel.OnItemClicked(this, multi);
                else
                    SetSelected(!isSelected);
            }
            eventData.Use();
        }
        else if (eventData.button == PointerEventData.InputButton.Right)
        {
            SVNLogBridge.LogLine($"[ContextMenu] r{revisionNumber} | {rawAuthor} | {rawBranchName}");
            eventData.Use();
        }
    }

    private void OnEditMessageClicked()
    {
        long revAtOpen = revisionNumber;
        EditMessagePopup.Show(revAtOpen, rawMessage, svnManager, newMessage =>
        {
            if (revisionNumber != revAtOpen) return;
            rawMessage = newMessage ?? "";
            rawDisplayMessage = FirstLine(rawMessage);
            ApplyHighlight(currentFilter);
        });
    }

    public void ApplyHighlight(string filter)
    {
        currentFilter = filter;

        if (revisionText != null)
            revisionText.text = "<color=white><b>" + GetMarkedText(rawRevisionStr, filter) + "</b></color>";
        if (authorText != null)
            authorText.text = "<color=#FFFFFF>" + GetMarkedText(rawAuthor, filter) + "</color>";
        if (branchNameText != null)
            branchNameText.text = "<mark=" + branchHexColor + "66><color=#FFFFFF><b>[ " + GetMarkedText(rawBranchName, filter) + " ]</b></color></mark>";
        if (messageText != null)
            messageText.text = "<color=#FFFFFF>" + GetMarkedText(rawDisplayMessage, filter) + "</color>";
        if (dateText != null)
            dateText.text = "<color=#CCCCCC>" + GetMarkedText(rawDate, filter) + "</color>";
        if (contextInfoText != null)
        {
            contextInfoText.text = !string.IsNullOrEmpty(rawContextLabel)
                ? BuildSmartContextLabel(rawContextLabel, filter)
                : "";
        }
    }

    private string GetMarkedText(string text, string filter)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (string.IsNullOrEmpty(filter)) return EscapeTmp(text);

        int idx = text.IndexOf(filter, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return EscapeTmp(text);

        Sb.Clear();
        int pos = 0;
        while (idx >= 0)
        {
            AppendEscaped(Sb, text, pos, idx - pos);
            Sb.Append("<mark=#FFFF00AA>");
            AppendEscaped(Sb, text, idx, filter.Length);
            Sb.Append("</mark>");
            pos = idx + filter.Length;
            if (pos >= text.Length) break;
            idx = text.IndexOf(filter, pos, StringComparison.OrdinalIgnoreCase);
        }
        if (pos < text.Length) AppendEscaped(Sb, text, pos, text.Length - pos);
        return Sb.ToString();
    }

    private static string EscapeTmp(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0) return text;
        return text.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
    }

    private static void AppendEscaped(StringBuilder sb, string text, int start, int length)
    {
        int end = start + length;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (c == '<') sb.Append("<noparse><</noparse>");
            else if (c == '>') sb.Append("<noparse>></noparse>");
            else sb.Append(c);
        }
    }

    public void OnItemClicked() => SetExpanded(!isExpanded);

    public void SetExpanded(bool state)
    {
        if (state == isExpanded) return;
        isExpanded = state;
        StopFileBuild();

        if (isExpanded)
        {
            if (filesContainer != null) filesContainer.SetActive(true);
            _fileBuildCoroutine = StartCoroutine(BuildFileButtonsRoutine());
        }
        else
        {
            ClearFiles();
            if (filesContainer != null) filesContainer.SetActive(false);

            if (OnHeightChanged != null)
            {
                StartCoroutine(ResetHeightAfterCollapse());
            }
        }

        RefreshLayout();
        NotifyHeightChanged();
    }

    private void NotifyHeightChanged()
    {
        if (OnHeightChanged == null) return;
        StartCoroutine(WaitAndNotifyHeight());
    }

    private IEnumerator WaitAndNotifyHeight()
    {
        yield return null;
        yield return new WaitForEndOfFrame();

        var rt = GetComponent<RectTransform>();
        if (rt != null)
        {
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
            LayoutRebuilder.MarkLayoutForRebuild(rt);

            yield return null;
            yield return new WaitForEndOfFrame();

            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(rt);

            float height = rt.rect.height;
            if (height < 10) height = 30;

            OnHeightChanged?.Invoke(height);
        }
    }

    private IEnumerator ResetHeightAfterCollapse()
    {
        yield return null;
        yield return new WaitForEndOfFrame();

        var rt = GetComponent<RectTransform>();
        if (rt != null)
        {
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(rt);

            float height = rt.rect.height;
            if (height < 10) height = 30;

            OnHeightChanged?.Invoke(height);
        }
    }

    private void StopFileBuild()
    {
        if (_fileBuildCoroutine == null) return;
        StopCoroutine(_fileBuildCoroutine);
        _fileBuildCoroutine = null;
    }

    private void RebuildFilesAsync()
    {
        StopFileBuild();
        if (isExpanded)
            _fileBuildCoroutine = StartCoroutine(BuildFileButtonsRoutine());
    }

    private static void ParseChangedPath(string raw, out char status, out string path)
    {
        status = '?';
        path = raw.Trim();

        if (path.Length >= 2 && path[1] == ' ')
        {
            char s = char.ToUpperInvariant(path[0]);
            if (s == 'A' || s == 'M' || s == 'D' || s == 'R' || s == 'C' || s == '?' || s == '!' || s == '~')
            {
                status = s;
                path = path.Substring(2).Trim();
            }
        }

        int copyFrom = path.LastIndexOf(" (from ", StringComparison.Ordinal);
        if (copyFrom > 0 && path.EndsWith(")", StringComparison.Ordinal))
            path = path.Substring(0, copyFrom).Trim();
    }

    private IEnumerator BuildFileButtonsRoutine()
    {
        ClearFiles();

        if (changedPaths == null || changedPaths.Count == 0)
        {
            if (summaryText != null)
                summaryText.text = "<color=#BBBBBB><i>No file data available.</i></color>";
            _fileBuildCoroutine = null;
            yield break;
        }

        string fileFilter = fileFilterInput != null ? fileFilterInput.text.Trim() : string.Empty;
        bool hasFilter = !string.IsNullOrEmpty(fileFilter);

        int added = 0, modified = 0, deleted = 0, shown = 0;

        foreach (var group in fileGroups.Values) group.Clear();

        for (int i = 0; i < changedPaths.Count; i++)
        {
            string raw = changedPaths[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;

            ParseChangedPath(raw, out char status, out string filePath);

            if (hasFilter && filePath.IndexOf(fileFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (!fileGroups.TryGetValue(status, out var list))
                list = fileGroups['?'];
            list.Add(filePath);

            if (status == 'A') added++;
            else if (status == 'M') modified++;
            else if (status == 'D') deleted++;
        }

        int activeItemIndex = 0;
        int processedThisFrame = 0;
        const int FilesPerFrame = 60;

        IEnumerator AddGroup(char status, string title, string color, List<string> list)
        {
            if (list.Count == 0) yield break;

            Sb.Clear();
            Sb.Append("<b>").Append(title).Append(" (").Append(list.Count).Append(")</b>");
            string headerText = Sb.ToString();

            var headerScript = GetPooledItem(activeItemIndex++);
            if (headerScript != null)
                headerScript.Setup("[" + status + "]", headerText, color, revisionNumber, svnManager,
                                   displayPath: headerText, header: true);

            for (int i = 0; i < list.Count; i++)
            {
                string fPath = list[i];
                string highlighted = hasFilter ? GetMarkedText(fPath, fileFilter) : fPath;

                var script = GetPooledItem(activeItemIndex++);
                if (script != null)
                    script.Setup("[" + status + "]", fPath, color, revisionNumber, svnManager, highlighted);

                shown++;
                if (++processedThisFrame >= FilesPerFrame)
                {
                    processedThisFrame = 0;
                    yield return null;
                }
            }
        }

        yield return AddGroup('A', "Added", "#55FF55", fileGroups['A']);
        yield return AddGroup('M', "Modified", "#FFFF55", fileGroups['M']);
        yield return AddGroup('D', "Deleted", "#FF9900", fileGroups['D']);
        yield return AddGroup('R', "Replaced", "#FFAAFF", fileGroups['R']);
        yield return AddGroup('?', "Other", "yellow", fileGroups['?']);

        if (summaryText != null)
        {
            Sb.Clear();
            Sb.Append("<size=85%><b>Summary:</b> ")
              .Append("<color=#55FF55>").Append(added).Append("A</color> ")
              .Append("<color=#FFFF55>").Append(modified).Append("M</color> ")
              .Append("<color=#FF9900>").Append(deleted).Append("D</color> • shown ")
              .Append(shown).Append('/').Append(changedPaths.Count).Append("</size>");
            summaryText.text = Sb.ToString();
        }

        RefreshLayout();
        _fileBuildCoroutine = null;
    }

    private SVNFileItem GetPooledItem(int index)
    {
        if (fileButtonPrefab == null || scrollContent == null) return null;

        SVNFileItem script;
        if (index < itemPool.Count)
        {
            script = itemPool[index];
            if (script == null) return null;
            script.gameObject.SetActive(true);
        }
        else
        {
            var go = Instantiate(fileButtonPrefab, scrollContent);
            script = go.GetComponent<SVNFileItem>();
            if (script == null)
            {
                SVNLogBridge.LogError("[SVNGraphItem] fileButtonPrefab has no SVNFileItem component.");
                Destroy(go);
                return null;
            }
            itemPool.Add(script);
        }

        if (script.transform.parent != scrollContent)
            script.transform.SetParent(scrollContent, false);
        script.transform.SetSiblingIndex(index);
        return script;
    }

    private void ClearFiles()
    {
        for (int i = 0; i < itemPool.Count; i++)
        {
            if (itemPool[i] != null)
                itemPool[i].gameObject.SetActive(false);
        }
    }

    private void MarkLayoutDirty()
    {
        if (transform is RectTransform rt)
            LayoutRebuilder.MarkLayoutForRebuild(rt);
        if (transform.parent is RectTransform parentRt)
            LayoutRebuilder.MarkLayoutForRebuild(parentRt);
    }

    private void RefreshLayout()
    {
        if (transform is RectTransform rt)
            LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
        if (transform.parent is RectTransform parentRt)
            LayoutRebuilder.ForceRebuildLayoutImmediate(parentRt);
    }

    public void SetChangedPaths(List<string> paths)
    {
        changedPaths = paths ?? new List<string>();
        if (isExpanded) RebuildFilesAsync();
    }
}