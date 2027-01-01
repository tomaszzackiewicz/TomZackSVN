using SVN.Core;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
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
    // Stary tryb: rozwijana zawartość siedzi w prefabie wiersza.
    // Nowy tryb: te pola zostają puste, a zawartość powstaje dopiero
    // przy pierwszym rozwinięciu z expandedContentPrefab.
    public GameObject filesContainer;
    public Transform scrollContent;
    public TextMeshProUGUI summaryText;
    public GameObject fileButtonPrefab;
    public TMP_InputField fileFilterInput;

    [Header("Lazy Expanded Content")]
    public GameObject expandedContentPrefab;
    public Transform expandedContentParent;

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
    private bool _fullDetailsLoaded;
    private SVNManager svnManager;

    private Coroutine _fileBuildCoroutine;
    private Coroutine _heightCoroutine;
    private Coroutine _filterCoroutine;

    // Token stanu. Każde Setup, zwinięcie/rozwinięcie, rebuild listy plików
    // i wyłączenie itemu unieważnia stare coroutine'y po recyklingu.
    private int _stateVersion;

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

    private static readonly List<string> EmptyChangedPaths = new List<string>(0);
    private static readonly Dictionary<string, DateTime> ParsedDateCache =
        new Dictionary<string, DateTime>();
    private static readonly Dictionary<string, string> ValidatedColorCache =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private readonly StringBuilder Sb = new StringBuilder(256);

    private readonly Dictionary<char, List<string>> fileGroups = new Dictionary<char, List<string>>(6)
    {
        ['A'] = new List<string>(16),
        ['M'] = new List<string>(16),
        ['D'] = new List<string>(16),
        ['R'] = new List<string>(4),
        ['C'] = new List<string>(4),
        ['?'] = new List<string>(8)
    };

    private readonly List<SVNFileItem> itemPool = new List<SVNFileItem>(32);
    private int _activeFileItemCount;
    private bool _expandedContentInstantiated;

    public string GetBranchName() => rawBranchName;
    public string GetMessage() => rawMessage;
    public string GetAuthor() => rawAuthor;
    public long GetRevision() => revisionNumber;
    public List<string> GetChangedPaths() => changedPaths;
    public string GetDate() => rawDate;
    public bool IsSelected => isSelected;
    public bool IsExpanded => isExpanded;
    public bool HasFullDetailsLoaded => _fullDetailsLoaded;
    public string CurrentFilter => currentFilter;

    private void Awake()
    {
        if (editMessageButton != null)
        {
            editMessageButton.onClick.RemoveListener(OnEditMessageClicked);
            editMessageButton.onClick.AddListener(OnEditMessageClicked);
        }

        // Jeżeli podpięty jest osobny prefab rozwijanej zawartości,
        // a stary kontener nadal siedzi w prefabie wiersza, usuń go.
        // Uwaga: prawdziwy zysk daje dopiero usunięcie kontenera
        // z prefaba wiersza w edytorze, bo inaczej Unity i tak
        // klonuje go przy każdym Instantiate wiersza.
        if (expandedContentPrefab != null && filesContainer != null &&
            filesContainer.transform.IsChildOf(transform))
        {
            filesContainer.SetActive(false);
            Destroy(filesContainer);
            filesContainer = null;
            scrollContent = null;
            summaryText = null;
            fileFilterInput = null;
        }

        if (fileFilterInput != null)
        {
            fileFilterInput.onValueChanged.RemoveListener(OnFileFilterChanged);
            fileFilterInput.onValueChanged.AddListener(OnFileFilterChanged);
        }

        if (filesContainer != null)
            ConfigureScrollContentLayout();
    }

    private void OnEnable()
    {
        UpdateBackground();

        // OnDisable zatrzymuje coroutine'y i usuwa rozwijaną zawartość.
        // Jeżeli panel był tylko ukryty, a item pozostał rozwinięty,
        // odtwórz zawartość i zbuduj listę plików jeszcze raz.
        if (isExpanded && _fileBuildCoroutine == null &&
            EnsureExpandedContent())
        {
            SetActiveIfChanged(filesContainer, true);
            RebuildFilesAsync();
        }
    }

    private void OnDisable()
    {
        _stateVersion++;
        _fileBuildCoroutine = null;
        _heightCoroutine = null;
        _filterCoroutine = null;
        isHovered = false;
        ReleaseExpandedContent();
        UpdateBackground();
    }

    private void OnDestroy()
    {
        if (editMessageButton != null)
            editMessageButton.onClick.RemoveListener(OnEditMessageClicked);

        if (fileFilterInput != null)
            fileFilterInput.onValueChanged.RemoveListener(OnFileFilterChanged);
    }

    private void OnFileFilterChanged(string _)
    {
        if (!isExpanded)
            return;

        StopFilterDebounce();
        _filterCoroutine = StartCoroutine(FileFilterDebounceRoutine(_stateVersion));
    }

    private IEnumerator FileFilterDebounceRoutine(int version)
    {
        yield return new WaitForSecondsRealtime(0.15f);

        _filterCoroutine = null;

        if (version != _stateVersion || !isExpanded)
            yield break;

        RebuildFilesAsync();
    }

    private void ConfigureScrollContentLayout()
    {
        if (scrollContent == null)
            return;

        var layoutGroup = scrollContent.GetComponent<VerticalLayoutGroup>();
        if (layoutGroup == null)
            layoutGroup = scrollContent.gameObject.AddComponent<VerticalLayoutGroup>();

        layoutGroup.childAlignment = TextAnchor.UpperLeft;
        layoutGroup.childControlWidth = true;
        layoutGroup.childControlHeight = true;
        layoutGroup.childForceExpandWidth = true;
        layoutGroup.childForceExpandHeight = false;

        var sizeFitter = scrollContent.GetComponent<ContentSizeFitter>();
        if (sizeFitter == null)
            sizeFitter = scrollContent.gameObject.AddComponent<ContentSizeFitter>();

        sizeFitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
        sizeFitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
    }

    private static void SetTextIfChanged(TextMeshProUGUI text, string value)
    {
        if (text == null)
            return;

        value = value ?? string.Empty;
        if (!string.Equals(text.text, value, StringComparison.Ordinal))
            text.text = value;
    }

    private static void SetActiveIfChanged(GameObject go, bool active)
    {
        if (go != null && go.activeSelf != active)
            go.SetActive(active);
    }

    public void Setup(
        string graphUnused,
        SVNRevisionNode node,
        string branchName,
        string hexColor,
        SVNManager mgr,
        string contextLabel = "",
        NodeType nodeType = NodeType.Unknown,
        bool isBranchPoint = false,
        GraphData.NodeInfo details = default,
        bool loadFullDetails = false)
    {
        _stateVersion++;
        StopFileBuild();
        StopHeightNotification();
        StopFilterDebounce();

        isExpanded = false;
        isSelected = false;
        isHovered = false;
        currentFilter = null;
        _fullDetailsLoaded = false;

        ClearFiles();
        ReleaseExpandedContent();
        SetActiveIfChanged(filesContainer, false);

        if (fileFilterInput != null && fileFilterInput.text.Length > 0)
            fileFilterInput.SetTextWithoutNotify(string.Empty);

        SetTextIfChanged(summaryText, string.Empty);

        svnManager = mgr;
        revisionNumber = node?.Revision ?? 0;
        branchHexColor = ValidateHexColor(hexColor, "#FFFFFF");
        // Bez kopii listy: przy dużej rewizji to tysiące stringów
        // kopiowanych przy każdym recyklingu itemu. Lista jest tylko
        // czytana, a SetChangedPaths nadal robi własną kopię.
        changedPaths = node?.ChangedPaths ?? EmptyChangedPaths;
        rawContextLabel = contextLabel ?? string.Empty;
        this.isBranchPoint = isBranchPoint;
        this.nodeType = nodeType;
        rawAuthor = string.IsNullOrEmpty(node?.Author) ? "Unknown" : node.Author;
        rawBranchName = string.IsNullOrEmpty(branchName) ? "trunk" : branchName;
        rawRevisionStr = "r" + revisionNumber.ToString(CultureInfo.InvariantCulture);
        rawMessage = node?.Message ?? string.Empty;
        rawDisplayMessage = FirstLine(rawMessage);
        rawDate = FormatDate(node?.Date);

        _originalNode = node;
        _originalDetails = details;

        if (editMessageButton != null)
        {
            string currentUser = mgr != null ? mgr.CurrentUserName : null;
            bool isOwnCommit =
                !string.IsNullOrEmpty(currentUser) &&
                currentUser != "Unknown" &&
                string.Equals(currentUser, node?.Author, StringComparison.OrdinalIgnoreCase);

            editMessageButton.interactable = isOwnCommit;
        }

        if (graphVisualText != null)
        {
            SetActiveIfChanged(graphVisualText.gameObject, true);

            if (!string.IsNullOrEmpty(details.MergeSource))
                SetTextIfChanged(graphVisualText, "<color=#FF88FF>◉</color>");
            else if (isBranchPoint)
                SetTextIfChanged(graphVisualText, "<color=#55FF55>▣</color>");
            else if (nodeType == NodeType.Trunk)
                SetTextIfChanged(graphVisualText, "<color=#3B82F6>■</color>");
            else if (nodeType == NodeType.Tag)
                SetTextIfChanged(graphVisualText, "<color=" + branchHexColor + ">◆</color>");
            else if (details.HasMergeInfoChange)
                SetTextIfChanged(graphVisualText, "<color=#FFAA00>⚡</color>");
            else
                SetTextIfChanged(graphVisualText, "<color=" + branchHexColor + ">●</color>");
        }

        SetTextIfChanged(branchNameText,
            "<mark=" + GetMarkColor(branchHexColor) + "><color=#FFFFFF><b>[ " +
            EscapeTmp(rawBranchName) +
            " ]</b></color></mark>");

        SetTextIfChanged(revisionText,
            "<color=white><b>" + rawRevisionStr + "</b></color>");
        SetTextIfChanged(authorText,
            "<color=#FFFFFF>" + EscapeTmp(rawAuthor) + "</color>");
        SetTextIfChanged(messageText,
            "<color=#FFFFFF>" + EscapeTmp(rawDisplayMessage) + "</color>");
        SetTextIfChanged(dateText,
            "<color=#CCCCCC>" + EscapeTmp(rawDate) + "</color>");

        if (contextInfoText != null)
        {
            SetActiveIfChanged(contextInfoText.gameObject, true);
            SetTextIfChanged(contextInfoText,
                !string.IsNullOrEmpty(rawContextLabel)
                    ? BuildSmartContextLabel(rawContextLabel)
                    : string.Empty);
        }

        if (filesSummaryText != null)
        {
            if (loadFullDetails)
            {
                string summary = BuildFilesSummary(details);
                SetActiveIfChanged(filesSummaryText.gameObject, summary.Length > 0);
                SetTextIfChanged(filesSummaryText, summary);
            }
            else
            {
                SetActiveIfChanged(filesSummaryText.gameObject, false);
                SetTextIfChanged(filesSummaryText, string.Empty);
            }
        }

        _fullDetailsLoaded = loadFullDetails;
        UpdateBackground();
    }

    public void LoadFullDetails()
    {
        if (_fullDetailsLoaded)
            return;

        _fullDetailsLoaded = true;

        if (filesSummaryText != null)
        {
            string summary = BuildFilesSummary(_originalDetails);
            SetActiveIfChanged(filesSummaryText.gameObject, summary.Length > 0);
            SetTextIfChanged(filesSummaryText, summary);
        }

        if (_fileBuildCoroutine == null)
            QueueHeightNotification();
    }

    private string BuildFilesSummary(GraphData.NodeInfo details)
    {
        int added = details.AddedCount;
        int modified = details.ModifiedCount;
        int deleted = details.DeletedCount;
        int replaced = details.ReplacedCount;
        int conflicted = details.ConflictedCount;
        int other = details.OtherCount;

        if (added + modified + deleted + replaced + conflicted + other == 0 &&
            changedPaths != null)
        {
            for (int i = 0; i < changedPaths.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(changedPaths[i]))
                    continue;

                ParseChangedPath(changedPaths[i], out char status, out _);

                switch (status)
                {
                    case 'A': added++; break;
                    case 'M': modified++; break;
                    case 'D': deleted++; break;
                    case 'R': replaced++; break;
                    case 'C': conflicted++; break;
                    default: other++; break;
                }
            }
        }

        if (added + modified + deleted + replaced + conflicted + other == 0)
            return string.Empty;

        Sb.Clear();
        Sb.Append("<size=85%>");

        if (added > 0)
            Sb.Append("<color=#55FF55>+</color><color=#FFFFFF>").Append(added).Append("</color> ");
        if (modified > 0)
            Sb.Append("<color=#FFFF55>~</color><color=#FFFFFF>").Append(modified).Append("</color> ");
        if (deleted > 0)
            Sb.Append("<color=#FF9900>-</color><color=#FFFFFF>").Append(deleted).Append("</color> ");
        if (replaced > 0)
            Sb.Append("<color=#FFAAFF>R</color><color=#FFFFFF>").Append(replaced).Append("</color> ");
        if (conflicted > 0)
            Sb.Append("<color=#FF5555>C</color><color=#FFFFFF>").Append(conflicted).Append("</color> ");
        if (other > 0)
            Sb.Append("<color=#BBBBBB>?</color><color=#FFFFFF>").Append(other).Append("</color>");

        Sb.Append("</size>");
        return Sb.ToString();
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        int newline = text.IndexOf('\n');
        if (newline < 0)
            return text.Trim();

        string first = text.Substring(0, newline).Trim();
        string rest = text.Substring(newline + 1).Trim();
        return rest.Length > 0 ? first + " …" : first;
    }

    private string FormatDate(string date)
    {
        commitDateUtc = default;

        if (string.IsNullOrEmpty(date))
            return string.Empty;

        if (ParsedDateCache.TryGetValue(date, out commitDateUtc))
        {
            // Data już parsowana wcześniej, np. przy scrollu w górę.
        }
        else if (DateTimeOffset.TryParse(
                date,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var dto))
        {
            commitDateUtc = dto.UtcDateTime;
            CacheParsedDate(date, commitDateUtc);
        }
        else if (DateTime.TryParse(
                     date,
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                     out var dt))
        {
            commitDateUtc = dt;
            CacheParsedDate(date, commitDateUtc);
        }
        else
        {
            return date;
        }

        Sb.Clear();
        FormatRelativeTime(commitDateUtc, Sb);
        Sb.Append(" • ")
          .Append(commitDateUtc.ToLocalTime().ToString(
              "yyyy-MM-dd HH:mm",
              CultureInfo.InvariantCulture));
        return Sb.ToString();
    }

    private static void CacheParsedDate(string date, DateTime utc)
    {
        if (ParsedDateCache.Count > 4096)
            ParsedDateCache.Clear();

        ParsedDateCache[date] = utc;
    }

    private void FormatRelativeTime(DateTime utc, StringBuilder builder)
    {
        var span = DateTime.UtcNow - utc;

        if (span.TotalMinutes < -1)
            builder.Append(utc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        else if (span.TotalMinutes < 1)
            builder.Append("just now");
        else if (span.TotalMinutes < 60)
            AppendUnit(builder, (int)span.TotalMinutes, "min");
        else if (span.TotalHours < 24)
            AppendUnit(builder, (int)span.TotalHours, "hour");
        else if (span.TotalDays < 7)
            AppendUnit(builder, (int)span.TotalDays, "day");
        else if (span.TotalDays < 30)
            AppendUnit(builder, (int)(span.TotalDays / 7), "week");
        else if (span.TotalDays < 365)
            AppendUnit(builder, (int)(span.TotalDays / 30), "month");
        else
            builder.Append(utc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static void AppendUnit(StringBuilder builder, int value, string unit)
    {
        builder.Append(value).Append(' ').Append(unit);
        if (value != 1 && unit != "min")
            builder.Append('s');
        builder.Append(" ago");
    }

    private string BuildSmartContextLabel(string contextLabel, string filter = null)
    {
        if (string.IsNullOrEmpty(contextLabel))
            return string.Empty;

        // Ręczne zdjęcie tagów TMP zamiast dwóch regexów przy każdym Setup.
        Sb.Clear();
        bool inTag = false;
        for (int i = 0; i < contextLabel.Length; i++)
        {
            char c = contextLabel[i];
            if (c == '<') inTag = true;
            else if (c == '>') inTag = false;
            else if (!inTag) Sb.Append(c);
        }

        string plain = Sb.ToString().Trim();
        if (plain.Length == 0)
            return string.Empty;

        string color = "#BBBBBB";
        int colorIndex = contextLabel.IndexOf("<color=", StringComparison.OrdinalIgnoreCase);
        if (colorIndex >= 0)
        {
            int valueStart = colorIndex + 7;
            int valueEnd = contextLabel.IndexOf('>', valueStart);
            if (valueEnd > valueStart)
            {
                string rawColor = contextLabel
                    .Substring(valueStart, valueEnd - valueStart)
                    .Trim().Trim('"', '\'');
                color = ValidateHexColor(rawColor, color);
            }
        }

        string display = plain;

        if (plain.Length > 50)
        {
            int revisionIndex = plain.LastIndexOf(" r", StringComparison.Ordinal);

            if (revisionIndex > 10)
            {
                string prefix = plain.Substring(0, revisionIndex).Trim();
                if (prefix.Length > 25)
                    prefix = prefix.Substring(0, 22) + "...";

                display = prefix + plain.Substring(revisionIndex);
            }
            else
            {
                display = plain.Substring(0, 47) + "...";
            }
        }

        string marked = GetMarkedText(display, filter);
        return "<color=" + color + "><size=85%><i>" + marked + "</i></size></color>";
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
        if (backgroundImage == null)
            return;

        backgroundImage.color = isSelected
            ? selectedColor
            : isHovered
                ? hoverColor
                : normalColor;
    }

    public void OnPointerClick(PointerEventData eventData)
    {
        if (eventData == null)
            return;

        var hitGo = eventData.pointerCurrentRaycast.gameObject;
        if (hitGo == null)
            return;

        if (hitGo != gameObject && !hitGo.transform.IsChildOf(transform))
            return;

        // Kliknięcia w listę plików, filtr, scrollbar i przyciski należą
        // do dzieci. Główny wiersz obsługuje tylko własne teksty i tło.
        if (IsInteractiveChild(hitGo))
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
                    LoadFullDetails();

                bool multi = false;
                try
                {
                    multi =
                        Input.GetKey(KeyCode.LeftControl) ||
                        Input.GetKey(KeyCode.RightControl);
                }
                catch (InvalidOperationException)
                {
                }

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
            SVNLogBridge.LogLine(
                $"[ContextMenu] r{revisionNumber} | {rawAuthor} | {rawBranchName}");
            eventData.Use();
        }
    }

    private bool IsInteractiveChild(GameObject hitGo)
    {
        Transform current = hitGo.transform;

        while (current != null && current != transform)
        {
            if (filesContainer != null && current == filesContainer.transform)
                return true;

            if (current.GetComponent<Selectable>() != null)
                return true;

            if (current.GetComponent<TMP_InputField>() != null)
                return true;

            if (current.GetComponent<Scrollbar>() != null)
                return true;

            current = current.parent;
        }

        return false;
    }

    private void OnEditMessageClicked()
    {
        long revisionAtOpen = revisionNumber;
        int versionAtOpen = _stateVersion;
        string messageAtOpen = rawMessage;
        var managerAtOpen = svnManager;

        EditMessagePopup.Show(revisionAtOpen, messageAtOpen, managerAtOpen, newMessage =>
        {
            if (versionAtOpen != _stateVersion || revisionNumber != revisionAtOpen)
                return;

            rawMessage = newMessage ?? string.Empty;
            rawDisplayMessage = FirstLine(rawMessage);
            ApplyHighlight(currentFilter);
        });
    }

    public void ApplyHighlight(string filter)
    {
        currentFilter = string.IsNullOrEmpty(filter) ? null : filter;

        if (revisionText != null)
        {
            revisionText.text =
                "<color=white><b>" + GetMarkedText(rawRevisionStr, currentFilter) + "</b></color>";
        }

        if (authorText != null)
            authorText.text = "<color=#FFFFFF>" + GetMarkedText(rawAuthor, currentFilter) + "</color>";

        if (branchNameText != null)
        {
            branchNameText.text =
                "<mark=" + GetMarkColor(branchHexColor) + "><color=#FFFFFF><b>[ " +
                GetMarkedText(rawBranchName, currentFilter) +
                " ]</b></color></mark>";
        }

        if (messageText != null)
        {
            messageText.text =
                "<color=#FFFFFF>" + GetMarkedText(rawDisplayMessage, currentFilter) + "</color>";
        }

        if (dateText != null)
            dateText.text = "<color=#CCCCCC>" + GetMarkedText(rawDate, currentFilter) + "</color>";

        if (contextInfoText != null)
        {
            contextInfoText.text = !string.IsNullOrEmpty(rawContextLabel)
                ? BuildSmartContextLabel(rawContextLabel, currentFilter)
                : string.Empty;
        }
    }

    private string GetMarkedText(string text, string filter)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (string.IsNullOrEmpty(filter))
            return EscapeTmp(text);

        int index = text.IndexOf(filter, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
            return EscapeTmp(text);

        Sb.Clear();
        int position = 0;

        while (index >= 0)
        {
            AppendEscaped(Sb, text, position, index - position);
            Sb.Append("<mark=#FFFF00AA>");
            AppendEscaped(Sb, text, index, filter.Length);
            Sb.Append("</mark>");

            position = index + filter.Length;
            if (position >= text.Length)
                break;

            index = text.IndexOf(filter, position, StringComparison.OrdinalIgnoreCase);
        }

        if (position < text.Length)
            AppendEscaped(Sb, text, position, text.Length - position);

        return Sb.ToString();
    }

    private static string EscapeTmp(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
            return text;

        return text
            .Replace("<", "<noparse><</noparse>")
            .Replace(">", "<noparse>></noparse>");
    }

    private static void AppendEscaped(StringBuilder builder, string text, int start, int length)
    {
        int end = start + length;

        for (int i = start; i < end; i++)
        {
            char c = text[i];

            if (c == '<')
                builder.Append("<noparse><</noparse>");
            else if (c == '>')
                builder.Append("<noparse>></noparse>");
            else
                builder.Append(c);
        }
    }

    private static string ValidateHexColor(string color, string fallback)
    {
        if (string.IsNullOrEmpty(color))
            return fallback;

        string trimmed = color.Trim();

        if (ValidatedColorCache.TryGetValue(trimmed, out string cached))
            return cached;

        bool valid = (trimmed.Length == 7 || trimmed.Length == 9) &&
                     trimmed[0] == '#';

        if (valid)
        {
            for (int i = 1; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool hex = (c >= '0' && c <= '9') ||
                           (c >= 'a' && c <= 'f') ||
                           (c >= 'A' && c <= 'F');
                if (!hex)
                {
                    valid = false;
                    break;
                }
            }
        }

        if (!valid)
            return fallback;

        if (ValidatedColorCache.Count > 256)
            ValidatedColorCache.Clear();

        ValidatedColorCache[trimmed] = trimmed;
        return trimmed;
    }

    private static string GetMarkColor(string color)
    {
        color = ValidateHexColor(color, "#FFFFFF");
        return color.Length == 7 ? color + "66" : color;
    }

    public void OnItemClicked() => SetExpanded(!isExpanded);

    /// <summary>
    /// Wywoływane przez VirtualList przed zwrotem wiersza do puli.
    /// Wiersz w puli ma być samą linią, bez rozwijanej zawartości.
    /// </summary>
    public void PrepareForPool()
    {
        _stateVersion++;
        StopFileBuild();
        StopHeightNotification();
        StopFilterDebounce();

        isExpanded = false;
        isSelected = false;
        isHovered = false;
        currentFilter = null;

        ClearFiles();
        SetActiveIfChanged(filesContainer, false);
        ReleaseExpandedContent();
        UpdateBackground();
    }

    private bool EnsureExpandedContent()
    {
        if (filesContainer != null)
            return true;

        if (expandedContentPrefab == null)
            return false;

        Transform parent = expandedContentParent != null
            ? expandedContentParent
            : transform;

        var instance = Instantiate(expandedContentPrefab, parent);
        instance.transform.SetAsLastSibling();

        filesContainer = instance;
        _expandedContentInstantiated = true;

        BindExpandedContentReferences(instance);
        SetActiveIfChanged(filesContainer, false);
        return true;
    }

    private void BindExpandedContentReferences(GameObject instance)
    {
        fileFilterInput = instance.GetComponentInChildren<TMP_InputField>(true);
        if (fileFilterInput != null)
        {
            fileFilterInput.onValueChanged.RemoveListener(OnFileFilterChanged);
            fileFilterInput.onValueChanged.AddListener(OnFileFilterChanged);
            fileFilterInput.SetTextWithoutNotify(string.Empty);
        }

        var scrollRect = instance.GetComponentInChildren<ScrollRect>(true);
        scrollContent = scrollRect != null ? scrollRect.content : null;

        if (scrollContent == null)
        {
            SVNLogBridge.LogError(
                "[SVNGraphItem] expandedContentPrefab has no ScrollRect/content.");
        }

        summaryText = null;
        var texts = instance.GetComponentsInChildren<TextMeshProUGUI>(true);

        for (int i = 0; i < texts.Length; i++)
        {
            if (texts[i].name.IndexOf("Summary", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                summaryText = texts[i];
                break;
            }
        }

        if (summaryText == null)
        {
            for (int i = 0; i < texts.Length; i++)
            {
                if (fileFilterInput == null ||
                    !texts[i].transform.IsChildOf(fileFilterInput.transform))
                {
                    summaryText = texts[i];
                    break;
                }
            }
        }

        ConfigureScrollContentLayout();
    }

    private void ReleaseExpandedContent()
    {
        if (!_expandedContentInstantiated)
            return;

        _expandedContentInstantiated = false;

        if (fileFilterInput != null)
            fileFilterInput.onValueChanged.RemoveListener(OnFileFilterChanged);

        if (filesContainer != null)
            Destroy(filesContainer);

        filesContainer = null;
        scrollContent = null;
        summaryText = null;
        fileFilterInput = null;

        // Itemy plików były dziećmi scrollContent, więc zniknęły
        // razem z kontenerem.
        itemPool.Clear();
        _activeFileItemCount = 0;
    }

    public void SetExpanded(bool state)
    {
        if (state == isExpanded)
            return;

        isExpanded = state;
        _stateVersion++;

        StopFileBuild();
        StopHeightNotification();
        StopFilterDebounce();

        if (isExpanded)
        {
            // Rozwijana zawartość powstaje dopiero teraz, przy kliknięciu,
            // a nie przy ładowaniu listy rewizji.
            if (!EnsureExpandedContent())
            {
                isExpanded = false;
                SVNLogBridge.LogError(
                    "[SVNGraphItem] No filesContainer and expandedContentPrefab is NULL.");
                return;
            }

            SetActiveIfChanged(filesContainer, true);

            if (!_fullDetailsLoaded)
                LoadFullDetails();

            _fileBuildCoroutine = gameObject.activeInHierarchy
                ? StartCoroutine(BuildFileButtonsRoutine(_stateVersion))
                : null;
        }
        else
        {
            ClearFiles();
            SetActiveIfChanged(filesContainer, false);
            ReleaseExpandedContent();

            RefreshLayout();
            QueueHeightNotification();
        }
    }

    public void SetChangedPaths(List<string> paths)
    {
        changedPaths = paths != null
            ? new List<string>(paths)
            : new List<string>();

        if (_fullDetailsLoaded && filesSummaryText != null)
        {
            string summary = BuildFilesSummary(_originalDetails);
            SetActiveIfChanged(filesSummaryText.gameObject, summary.Length > 0);
            SetTextIfChanged(filesSummaryText, summary);
        }

        if (isExpanded)
            RebuildFilesAsync();
    }

    private void QueueHeightNotification()
    {
        if (OnHeightChanged == null || !gameObject.activeInHierarchy)
            return;

        StopHeightNotification();
        _heightCoroutine = StartCoroutine(HeightNotificationRoutine(_stateVersion));
    }

    private IEnumerator HeightNotificationRoutine(int version)
    {
        yield return null;

        _heightCoroutine = null;

        if (version != _stateVersion)
            yield break;

        NotifyHeightChangedImmediate(version);
    }

    private void NotifyHeightChangedImmediate(int version)
    {
        if (version != _stateVersion)
            return;

        var callback = OnHeightChanged;
        if (callback == null)
            return;

        callback.Invoke(MeasurePreferredHeight());
    }

    private float MeasurePreferredHeight()
    {
        var rectTransform = transform as RectTransform;
        if (rectTransform == null)
            return 30f;

        LayoutRebuilder.ForceRebuildLayoutImmediate(rectTransform);

        float height = LayoutUtility.GetPreferredHeight(rectTransform);

        if (float.IsNaN(height) || float.IsInfinity(height) || height < 10f)
            height = rectTransform.rect.height;

        if (float.IsNaN(height) || float.IsInfinity(height) || height < 10f)
            height = 30f;

        return height;
    }

    private void StopFileBuild()
    {
        if (_fileBuildCoroutine == null)
            return;

        StopCoroutine(_fileBuildCoroutine);
        _fileBuildCoroutine = null;
    }

    private void StopHeightNotification()
    {
        if (_heightCoroutine == null)
            return;

        StopCoroutine(_heightCoroutine);
        _heightCoroutine = null;
    }

    private void StopFilterDebounce()
    {
        if (_filterCoroutine == null)
            return;

        StopCoroutine(_filterCoroutine);
        _filterCoroutine = null;
    }

    private void RebuildFilesAsync()
    {
        if (!isExpanded || !gameObject.activeInHierarchy)
            return;

        if (!EnsureExpandedContent())
            return;

        SetActiveIfChanged(filesContainer, true);

        _stateVersion++;
        StopFileBuild();
        StopHeightNotification();
        _fileBuildCoroutine = StartCoroutine(BuildFileButtonsRoutine(_stateVersion));
    }

    private static void ParseChangedPath(string raw, out char status, out string path)
    {
        status = '?';
        path = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();

        if (path.Length >= 2 && IsStatusChar(path[0]) && path[1] == ' ')
        {
            status = char.ToUpperInvariant(path[0]);
            path = path.Substring(2).TrimStart();
        }
        else if (path.Length >= 3 &&
                 IsStatusChar(path[0]) &&
                 path[1] == '+' &&
                 path[2] == ' ')
        {
            status = char.ToUpperInvariant(path[0]);
            path = path.Substring(3).TrimStart();
        }

        int copyFromIndex = path.LastIndexOf(" (from ", StringComparison.OrdinalIgnoreCase);
        if (copyFromIndex > 0 && path.EndsWith(")", StringComparison.Ordinal))
        {
            int insideStart = copyFromIndex + 7;
            int insideLength = path.Length - insideStart - 1;

            if (insideLength > 0)
            {
                string inside = path.Substring(insideStart, insideLength).Trim();
                int colon = inside.LastIndexOf(':');
                bool validCopyFrom = false;

                if (colon > 0 && colon < inside.Length - 1)
                {
                    validCopyFrom = long.TryParse(
                        inside.Substring(colon + 1).Trim(),
                        out _);
                }
                else if (inside.StartsWith("/", StringComparison.Ordinal))
                {
                    validCopyFrom = true;
                }

                if (validCopyFrom)
                    path = path.Substring(0, copyFromIndex).Trim();
            }
        }
    }

    private static bool IsStatusChar(char c)
    {
        switch (char.ToUpperInvariant(c))
        {
            case 'A':
            case 'M':
            case 'D':
            case 'R':
            case 'C':
            case '?':
            case '!':
            case '~':
                return true;
            default:
                return false;
        }
    }

    private IEnumerator BuildFileButtonsRoutine(int version)
    {
        ClearFiles();

        if (summaryText != null)
            summaryText.text = "<color=#BBBBBB><i>Loading files...</i></color>";

        // Najpierw pokaż sam kontener z filtrem i summary, żeby VirtualList
        // nie trzymał zwiniętej wysokości przez cały czas budowania listy.
        yield return null;

        if (version != _stateVersion || !isExpanded)
            yield break;

        RefreshLayout();
        NotifyHeightChangedImmediate(version);

        if (changedPaths == null || changedPaths.Count == 0)
        {
            if (summaryText != null)
                summaryText.text = "<color=#BBBBBB><i>No file data available.</i></color>";

            yield return null;

            if (version == _stateVersion && isExpanded)
            {
                RefreshLayout();
                NotifyHeightChangedImmediate(version);
            }

            if (version == _stateVersion)
                _fileBuildCoroutine = null;

            yield break;
        }

        string fileFilter = fileFilterInput != null
            ? fileFilterInput.text.Trim()
            : string.Empty;
        bool hasFilter = !string.IsNullOrEmpty(fileFilter);

        int totalPaths = 0;
        int added = 0;
        int modified = 0;
        int deleted = 0;
        int replaced = 0;
        int conflicted = 0;
        int other = 0;
        int shown = 0;

        foreach (var group in fileGroups.Values)
            group.Clear();

        for (int i = 0; i < changedPaths.Count; i++)
        {
            string raw = changedPaths[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            totalPaths++;
            ParseChangedPath(raw, out char status, out string filePath);

            if (hasFilter &&
                filePath.IndexOf(fileFilter, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            if (!fileGroups.TryGetValue(status, out var list))
                list = fileGroups['?'];

            list.Add(filePath);

            switch (status)
            {
                case 'A': added++; break;
                case 'M': modified++; break;
                case 'D': deleted++; break;
                case 'R': replaced++; break;
                case 'C': conflicted++; break;
                default: other++; break;
            }

            if (i > 0 && i % 2000 == 0)
            {
                yield return null;

                if (version != _stateVersion || !isExpanded)
                    yield break;
            }
        }

        int activeItemIndex = 0;
        int processedThisFrame = 0;
        const int filesPerFrame = 60;

        IEnumerator AddGroup(char status, string title, string color, List<string> list)
        {
            if (list.Count == 0)
                yield break;

            string headerText = "<b>" + title + " (" + list.Count + ")</b>";

            var headerScript = GetPooledItem(activeItemIndex++);
            if (headerScript != null)
            {
                headerScript.Setup(
                    "[" + status + "]",
                    headerText,
                    color,
                    revisionNumber,
                    svnManager,
                    displayPath: headerText,
                    header: true);
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (version != _stateVersion || !isExpanded)
                    yield break;

                string filePath = list[i];
                string displayPath = hasFilter
                    ? GetMarkedText(filePath, fileFilter)
                    : EscapeTmp(filePath);

                var script = GetPooledItem(activeItemIndex++);
                if (script != null)
                {
                    script.Setup(
                        "[" + status + "]",
                        filePath,
                        color,
                        revisionNumber,
                        svnManager,
                        displayPath);
                    shown++;
                }

                if (++processedThisFrame >= filesPerFrame)
                {
                    processedThisFrame = 0;
                    yield return null;
                }
            }
        }

        yield return AddGroup('A', "Added", "#55FF55", fileGroups['A']);
        if (version != _stateVersion || !isExpanded) yield break;

        yield return AddGroup('M', "Modified", "#FFFF55", fileGroups['M']);
        if (version != _stateVersion || !isExpanded) yield break;

        yield return AddGroup('D', "Deleted", "#FF9900", fileGroups['D']);
        if (version != _stateVersion || !isExpanded) yield break;

        yield return AddGroup('R', "Replaced", "#FFAAFF", fileGroups['R']);
        if (version != _stateVersion || !isExpanded) yield break;

        yield return AddGroup('C', "Conflicted", "#FF5555", fileGroups['C']);
        if (version != _stateVersion || !isExpanded) yield break;

        yield return AddGroup('?', "Other", "yellow", fileGroups['?']);
        if (version != _stateVersion || !isExpanded) yield break;

        if (summaryText != null)
        {
            Sb.Clear();
            Sb.Append("<size=85%><b>Summary:</b> ")
              .Append("<color=#55FF55>").Append(added).Append("A</color> ")
              .Append("<color=#FFFF55>").Append(modified).Append("M</color> ")
              .Append("<color=#FF9900>").Append(deleted).Append("D</color> ")
              .Append("<color=#FFAAFF>").Append(replaced).Append("R</color> ")
              .Append("<color=#FF5555>").Append(conflicted).Append("C</color> ")
              .Append("<color=#BBBBBB>").Append(other).Append("?</color> • shown ")
              .Append(shown).Append('/').Append(totalPaths)
              .Append("</size>");
            summaryText.text = Sb.ToString();
        }

        RefreshLayout();

        // Finalna wysokość dopiero po zbudowaniu wszystkich plików
        // i jednej klatce na przeliczenie layoutu.
        yield return null;

        if (version != _stateVersion || !isExpanded)
            yield break;

        RefreshLayout();
        NotifyHeightChangedImmediate(version);

        if (version == _stateVersion)
            _fileBuildCoroutine = null;
    }

    private SVNFileItem GetPooledItem(int index)
    {
        if (fileButtonPrefab == null || scrollContent == null)
            return null;

        SVNFileItem script = null;

        if (index < itemPool.Count)
            script = itemPool[index];

        if (script == null)
        {
            var go = Instantiate(fileButtonPrefab, scrollContent);
            script = go.GetComponent<SVNFileItem>();

            if (script == null)
            {
                SVNLogBridge.LogError(
                    "[SVNGraphItem] fileButtonPrefab has no SVNFileItem component.");
                Destroy(go);
                return null;
            }

            if (index < itemPool.Count)
                itemPool[index] = script;
            else
                itemPool.Add(script);
        }

        if (script.transform.parent != scrollContent)
            script.transform.SetParent(scrollContent, false);

        script.gameObject.SetActive(true);
        script.transform.SetSiblingIndex(index);

        if (index + 1 > _activeFileItemCount)
            _activeFileItemCount = index + 1;

        return script;
    }

    private void ClearFiles()
    {
        // Tylko itemy faktycznie pokazane. Po rozwinięciu rewizji
        // z tysiącami plików pula jest duża i nie ma sensu wołać
        // SetActive(false) na każdym przy każdym recyklingu wiersza.
        int count = Math.Min(_activeFileItemCount, itemPool.Count);

        for (int i = 0; i < count; i++)
        {
            if (itemPool[i] != null)
                itemPool[i].gameObject.SetActive(false);
        }

        _activeFileItemCount = 0;
    }

    private void MarkLayoutDirty()
    {
        if (transform is RectTransform rectTransform)
            LayoutRebuilder.MarkLayoutForRebuild(rectTransform);

        if (transform.parent is RectTransform parentRectTransform)
            LayoutRebuilder.MarkLayoutForRebuild(parentRectTransform);
    }

    private void RefreshLayout()
    {
        if (transform is RectTransform rectTransform)
            LayoutRebuilder.ForceRebuildLayoutImmediate(rectTransform);

        // Rodzic to content VirtualListy. Nie wymuszamy rebuilda całego
        // contentu, bo VirtualList sam pozycjonuje aktywne itemy.
        if (transform.parent is RectTransform parentRectTransform)
            LayoutRebuilder.MarkLayoutForRebuild(parentRectTransform);
    }
}