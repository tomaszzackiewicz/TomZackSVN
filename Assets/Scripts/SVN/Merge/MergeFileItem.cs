using System.Globalization;
using System.Text;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class MergeFileItem : MonoBehaviour
{
    [SerializeField] private TMP_Text filePathText;
    [SerializeField] private TMP_Text stateText;

    [Header("Single line layout")]
    [SerializeField] private bool showStateName = true;
    [SerializeField] private float stateColumnWidth = 118f;

    private void Awake()
    {
        ConfigureSingleLine();
    }

    public void Setup(SVNMerge.MergeFileInfo info)
    {
        ConfigureSingleLine();

        if (filePathText == null)
        {
            Debug.LogError(
                "[MergeFileItem] Assign filePathText in the Inspector.",
                this);
            return;
        }

        if (info == null)
        {
            filePathText.text = string.Empty;
            filePathText.color = SVNColors.StatusDefaultColor;
            Debug.LogWarning("[MergeFileItem] Merge file info is null.", this);
            return;
        }

        char state = char.ToUpperInvariant(info.State);
        string stateLabel = showStateName
            ? GetStateText(state)
            : state + ":";

        float columnWidth = showStateName
            ? Mathf.Max(stateColumnWidth, filePathText.fontSize * 6f)
            : Mathf.Max(34f, filePathText.fontSize * 2.2f);

        string column = columnWidth.ToString("0", CultureInfo.InvariantCulture);
        string stateHex = SVNColors.GetStatusHex(state.ToString());

        filePathText.color = SVNColors.StatusDefaultColor;
        filePathText.text =
            $"<color={stateHex}><b>{stateLabel}</b></color>" +
            $"<pos={column}>{EscapeRichText(info.Path)}";
    }

    private void ConfigureSingleLine()
    {
        // State is rendered inside filePathText now. Hiding the old
        // separate text removes the extra line from the prefab layout.
        if (stateText != null)
            stateText.gameObject.SetActive(false);

        if (filePathText == null)
            return;

        filePathText.richText = true;
        filePathText.enableWordWrapping = false;
        filePathText.overflowMode = TextOverflowModes.Ellipsis;
        filePathText.maxVisibleLines = 1;
        filePathText.alignment = TextAlignmentOptions.MidlineLeft;

        float rowHeight = Mathf.Max(24f, filePathText.fontSize + 8f);

        LayoutElement rootLayout = GetComponent<LayoutElement>();
        if (rootLayout == null)
            rootLayout = gameObject.AddComponent<LayoutElement>();

        rootLayout.minHeight = rowHeight;
        rootLayout.preferredHeight = rowHeight;
        rootLayout.flexibleHeight = 0f;

        LayoutElement textLayout =
            filePathText.GetComponent<LayoutElement>();
        if (textLayout == null)
            textLayout = filePathText.gameObject.AddComponent<LayoutElement>();

        textLayout.minHeight = rowHeight;
        textLayout.preferredHeight = rowHeight;
        textLayout.flexibleWidth = 1f;
        textLayout.flexibleHeight = 0f;
    }

    private static string EscapeRichText(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);

        foreach (char c in value)
        {
            if (c == '<')
                builder.Append("<noparse><</noparse>");
            else if (c == '>')
                builder.Append("<noparse>></noparse>");
            else
                builder.Append(c);
        }

        return builder.ToString();
    }

    private static string GetStateText(char state)
    {
        return state switch
        {
            'A' => "A: Added",
            'D' => "D: Deleted",
            'M' => "M: Modified",
            'C' => "C: Conflict",
            'R' => "R: Replaced",
            'U' => "U: Updated",
            'G' => "G: Merged",
            'E' => "E: Existed",
            _ => "?: Unknown"
        };
    }
}