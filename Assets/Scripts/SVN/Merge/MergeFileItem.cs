using SVN.Core;
using TMPro;
using UnityEngine;

public class MergeFileItem : MonoBehaviour
{
    [SerializeField] private TMP_Text filePathText;
    [SerializeField] private TMP_Text stateText;

    private static readonly Color AddedColor = new Color(0.33f, 1f, 0.33f);
    private static readonly Color DeletedColor = new Color(1f, 0.33f, 0.33f);
    private static readonly Color ModifiedColor = new Color(1f, 1f, 0.33f);
    private static readonly Color ConflictColor = new Color(1f, 0f, 1f);
    private static readonly Color ReplacedColor = new Color(1f, 0.65f, 0f);
    private static readonly Color UpdatedColor = new Color(0.33f, 0.8f, 1f);
    private static readonly Color MergedColor = new Color(0.33f, 1f, 0.8f);

    public void Setup(SVNMerge.MergeFileInfo info)
    {
        if (info == null)
        {
            if (filePathText != null)
            {
                filePathText.text = string.Empty;
                filePathText.color = Color.white;
            }

            if (stateText != null)
            {
                stateText.text = string.Empty;
                stateText.color = Color.white;
            }

            Debug.LogWarning("[MergeFileItem] Merge file info is null.", this);
            return;
        }

        if (filePathText == null || stateText == null)
        {
            Debug.LogError(
                "[MergeFileItem] Assign the text fields in the Inspector.",
                this);
            return;
        }

        char state = char.ToUpperInvariant(info.State);

        filePathText.text = info.Path ?? string.Empty;
        filePathText.color = Color.white;
        stateText.text = GetStateText(state);
        stateText.color = GetStateColor(state);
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
            _ => "?: Unknown"
        };
    }

    private static Color GetStateColor(char state)
    {
        return state switch
        {
            'A' => AddedColor,
            'D' => DeletedColor,
            'M' => ModifiedColor,
            'C' => ConflictColor,
            'R' => ReplacedColor,
            'U' => UpdatedColor,
            'G' => MergedColor,
            _ => Color.white
        };
    }
}