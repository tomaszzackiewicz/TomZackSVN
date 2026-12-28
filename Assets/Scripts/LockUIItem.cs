using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using SVN.Core;

public class LockUIItem : MonoBehaviour
{
    [Header("Text References")]
    public TextMeshProUGUI fileText;
    public TextMeshProUGUI infoText;
    public TextMeshProUGUI commentText;

    [Header("Action Controls")]
    public Button stealButton;
    public TextMeshProUGUI stealButtonText;
    public Button breakButton;
    public TextMeshProUGUI breakButtonText;

    private string _path;
    private Action _stealAction;
    private Action _breakAction;
    private TMP_Text _panelConsole;

    private bool _colorsInitialized;
    private Color _originalStealColor = Color.white;
    private Color _originalBreakColor = Color.white;

    private bool _awaitingStealConfirmation;
    private float _stealTimer;

    private bool _awaitingBreakConfirmation;
    private float _breakTimer;

    private const float ConfirmationTimeout = 3f;

    // Współdzielony bufor per-panel (O(n²) append fix): wiele LockUIItem
    // dzielących ten sam TMP_Text korzysta z jednego StringBuilder-a.
    private static readonly ConditionalWeakTable<TMP_Text, StringBuilder> _panelBuffers = new();

    private void Awake()
    {
        CaptureOriginalColorsIfNeeded();
    }

    private void OnDisable()
    {
        _awaitingStealConfirmation = false;
        _awaitingBreakConfirmation = false;
        _stealTimer = 0f;
        _breakTimer = 0f;
        enabled = false;
    }

    private void OnDestroy()
    {
        if (stealButton != null)
            stealButton.onClick.RemoveListener(OnStealClick);

        if (breakButton != null)
            breakButton.onClick.RemoveListener(OnBreakClick);

        _stealAction = null;
        _breakAction = null;
        _panelConsole = null;
    }

    public void Setup(
        string path,
        string owner,
        string date,
        string comment,
        bool isMe,
        Action onStealAction,
        Action onBreakAction = null,
        TMP_Text panelConsole = null)
    {
        _path = path ?? string.Empty;
        _stealAction = onStealAction;
        _breakAction = onBreakAction;
        _panelConsole = panelConsole;

        CaptureOriginalColorsIfNeeded();

        ResetStealState();
        ResetBreakState();

        if (fileText == null || infoText == null || stealButton == null)
        {
            Debug.LogError("[LockUIItem] Missing UI references in Inspector!", this);
            return;
        }

        string safePath = SanitizeRichText(_path);
        string safeOwner = SanitizeRichText(owner);
        string safeComment = SanitizeRichText(comment);

        fileText.text = $"<b>Path:</b> {safePath}";

        string formattedDate = date ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(date) &&
            DateTime.TryParse(
                date,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces,
                out DateTime parsedDate))
        {
            formattedDate = parsedDate.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        infoText.text = $"<b>Owner:</b> {(isMe ? "<color=green>YOU</color>" : safeOwner)}\n" +
                        $"<size=90%><color=#E6E6E6>Date: {formattedDate}</color></size>";

        if (commentText != null)
            commentText.text = string.IsNullOrEmpty(safeComment) ? string.Empty : $"<i>\"{safeComment}\"</i>";

        bool showActions = !isMe;
        stealButton.gameObject.SetActive(showActions);
        if (breakButton != null)
            breakButton.gameObject.SetActive(showActions);

        stealButton.onClick.RemoveListener(OnStealClick);
        stealButton.onClick.AddListener(OnStealClick);

        if (breakButton != null)
        {
            breakButton.onClick.RemoveListener(OnBreakClick);
            breakButton.onClick.AddListener(OnBreakClick);
        }

        enabled = false;
    }

    private void CaptureOriginalColorsIfNeeded()
    {
        if (_colorsInitialized) return;

        if (stealButton != null)
        {
            ColorBlock stealColors = stealButton.colors;
            _originalStealColor = stealColors.normalColor;
            _originalStealColor.a = 1f;
            stealColors.normalColor = _originalStealColor;
            stealButton.colors = stealColors;
        }

        if (breakButton != null)
        {
            ColorBlock breakColors = breakButton.colors;
            _originalBreakColor = breakColors.normalColor;
            _originalBreakColor.a = 1f;
            breakColors.normalColor = _originalBreakColor;
            breakButton.colors = breakColors;
        }

        _colorsInitialized = true;
    }

    private void Update()
    {
        if (_awaitingStealConfirmation)
        {
            _stealTimer -= Time.deltaTime;
            if (_stealTimer <= 0f)
                ResetStealState();
        }

        if (_awaitingBreakConfirmation)
        {
            _breakTimer -= Time.deltaTime;
            if (_breakTimer <= 0f)
                ResetBreakState();
        }
    }

    private void OnStealClick()
    {
        if (stealButton == null) return;

        if (!_awaitingStealConfirmation)
        {
            _awaitingStealConfirmation = true;
            _stealTimer = ConfirmationTimeout;
            ResetBreakState();
            enabled = true;

            if (stealButtonText != null)
                stealButtonText.text = "SURE?";

            ColorBlock colors = stealButton.colors;
            colors.normalColor = new Color(1f, 0f, 0f, 1f);
            stealButton.colors = colors;

            LogToPanel("<color=yellow>[Steal]</color> Click <b>SURE?</b> again to confirm force steal.");
        }
        else
        {
            string safePath = SanitizeRichText(_path);
            LogToPanel($"<color=#8B0000>>[Steal]</color> Force stealing lock: <b>{safePath}</b>...");
            Action action = _stealAction;
            ResetStealState();
            action?.Invoke();
        }
    }

    private void OnBreakClick()
    {
        if (breakButton == null) return;

        if (!_awaitingBreakConfirmation)
        {
            _awaitingBreakConfirmation = true;
            _breakTimer = ConfirmationTimeout;
            ResetStealState();
            enabled = true;

            if (breakButtonText != null)
                breakButtonText.text = "SURE?";

            ColorBlock colors = breakButton.colors;
            colors.normalColor = new Color(1f, 0.5f, 0f, 1f);
            breakButton.colors = colors;

            LogToPanel("<color=yellow>[Break]</color> Click <b>SURE?</b> again to confirm force break.");
        }
        else
        {
            string safePath = SanitizeRichText(_path);
            LogToPanel($"<color=#8B0000>>[Break]</color> Force breaking lock on server: <b>{safePath}</b>...");
            Action action = _breakAction;
            ResetBreakState();
            action?.Invoke();
        }
    }

    private void ResetStealState()
    {
        _awaitingStealConfirmation = false;
        _stealTimer = 0f;

        if (stealButtonText != null)
            stealButtonText.text = "Steal Lock";

        if (stealButton != null && _colorsInitialized)
        {
            ColorBlock colors = stealButton.colors;
            colors.normalColor = _originalStealColor;
            stealButton.colors = colors;
        }

        if (!_awaitingBreakConfirmation)
            enabled = false;
    }

    private void ResetBreakState()
    {
        _awaitingBreakConfirmation = false;
        _breakTimer = 0f;

        if (breakButtonText != null)
            breakButtonText.text = "Break Lock";

        if (breakButton != null && _colorsInitialized)
        {
            ColorBlock colors = breakButton.colors;
            colors.normalColor = _originalBreakColor;
            breakButton.colors = colors;
        }

        if (!_awaitingStealConfirmation)
            enabled = false;
    }

    private void LogToPanel(string msg)
    {
        if (_panelConsole == null || SVNLogBridge.IsShuttingDown) return;

        StringBuilder sb = _panelBuffers.GetOrCreateValue(_panelConsole);

        if (sb.Length > 0 && string.IsNullOrEmpty(_panelConsole.text))
            sb.Clear();

        sb.Append(msg).Append('\n');
        _panelConsole.text = sb.ToString();
    }

    private static string SanitizeRichText(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        return input.Replace("<", string.Empty).Replace(">", string.Empty);
    }

    /// <summary>
    /// Wywołać, gdy panel konsoli jest świadomie czyszczony (np. przy pełnym
    /// refreshu locków) — zwalnia bufor i zapobiega dorastaniu nieaktualnych linii.
    /// </summary>
    public static void ResetPanelBuffer(TMP_Text panel)
    {
        if (panel == null) return;
        if (_panelBuffers.TryGetValue(panel, out StringBuilder sb))
            sb.Clear();
    }
}
