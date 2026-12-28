using System;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using SVN.Core;

public class SVNConflictItem : MonoBehaviour
{
    [Header("UI References")]
    [SerializeField] private TMP_Text fileNameText;
    [SerializeField] private TMP_Text conflictTypeText;

    [Header("Buttons - Text / Manual / Binary")]
    [SerializeField] private Button mineButton;
    [SerializeField] private Button theirsButton;
    [SerializeField] private Button resolvedButton;
    [SerializeField] private Button openButton;

    [Header("Resolved Button Label (optional)")]
    [Tooltip("TMP_Text shown on the resolved button. The label changes per conflict type " +
             "(Manual: 'Mark resolved', Binary: 'Keep current file'). Leave empty to use the prefab's default text.")]
    [SerializeField] private TMP_Text resolvedButtonLabel;

    [Header("Buttons - Tree")]
    [SerializeField] private Button treeMineButton;
    [SerializeField] private Button treeTheirsButton;
    [SerializeField] private Button treeBaseButton;
    [SerializeField] private Button treeDeleteButton;

    private string _path = string.Empty;
    private int _actionInProgress;
    private bool _isDestroyed;

    public enum ConflictType { Text, Manual, Tree, Binary }

    private void Awake()
    {
        _isDestroyed = false;
    }

    private void OnDisable()
    {
        ClearAllListeners();
        Interlocked.Exchange(ref _actionInProgress, 0);
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        ClearAllListeners();
        Interlocked.Exchange(ref _actionInProgress, 0);
        _path = string.Empty;
    }

    public void Setup(string path, ConflictType type, bool hasMarkers, string treeReason = null)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

        _path = path ?? string.Empty;
        Interlocked.Exchange(ref _actionInProgress, 0);

        if (conflictTypeText != null)
        {
            string rawTypeText = type switch
            {
                ConflictType.Text => "Text conflict",
                ConflictType.Manual => "Manual conflict",
                ConflictType.Tree => string.IsNullOrWhiteSpace(treeReason)
                    ? "Tree conflict"
                    : $"Tree: {treeReason.Trim()}",
                ConflictType.Binary => "Binary conflict (no text merge)",
                _ => "Unknown"
            };

            string safeTypeText = SanitizeRichText(rawTypeText);
            if (safeTypeText.Length > 60)
                safeTypeText = safeTypeText.Substring(0, 57) + "...";

            conflictTypeText.text = safeTypeText;
        }

        if (fileNameText != null)
            fileNameText.text = SanitizeRichText(_path);

        ClearAllListeners();
        Hide(mineButton);
        Hide(theirsButton);
        Hide(resolvedButton);
        Hide(openButton);
        Hide(treeMineButton);
        Hide(treeTheirsButton);
        Hide(treeBaseButton);
        Hide(treeDeleteButton);

        if (type == ConflictType.Text)
        {
            Show(mineButton);
            Show(theirsButton);
            Show(openButton);

            SetTooltip(mineButton,
                "Keep YOUR local version (mine-full).\n" +
                "Discards all server changes for this file.");

            SetTooltip(theirsButton,
                "Take the SERVER version (theirs-full).\n" +
                "Discards all your local changes for this file.");

            SetTooltip(openButton,
                "Open the conflicted file.\n" +
                "Uses 3-way merge tool if configured,\n" +
                "otherwise opens in a text editor with conflict markers.");

            BindAsync(mineButton, r => r.ResolveSingleMine(_path));
            BindAsync(theirsButton, r => r.ResolveSingleTheirs(_path));
            BindAsync(openButton, r => r.OpenSingle(_path));
        }
        else if (type == ConflictType.Manual)
        {
            Show(openButton);
            Show(resolvedButton);

            SetResolvedButtonLabel("Mark resolved");

            SetTooltip(openButton,
                "Open the conflicted file.\n" +
                "Uses 3-way merge tool if configured,\n" +
                "otherwise opens in a text editor with conflict markers.");

            SetTooltip(resolvedButton,
                "Keep the CURRENT contents of the working file.\n" +
                "Use this AFTER manually resolving markers in your editor.\n" +
                "Disabled while conflict markers are still present.");

            BindAsync(openButton, r => r.OpenSingle(_path));

            if (resolvedButton != null)
                resolvedButton.interactable = !hasMarkers;

            BindAsync(resolvedButton, r => r.MarkSingleResolved(_path));
        }
        else if (type == ConflictType.Binary)
        {
            Show(mineButton);
            Show(theirsButton);
            Show(resolvedButton);

            SetResolvedButtonLabel("Keep current file");

            SetTooltip(mineButton,
                "Keep YOUR local binary (mine-full).\n" +
                "Restores the .mine copy over the working file.\n" +
                "Use this to undo a manual replacement.");

            SetTooltip(theirsButton,
                "Take the SERVER binary (theirs-full).\n" +
                "Overwrites the working file with the repository version.\n" +
                "Discards your local binary for this file.");

            SetTooltip(resolvedButton,
                "Keep the CURRENT file on disk unchanged.\n" +
                "Use this if you ALREADY copied the correct binary\n" +
                "over the working file (from a backup, branch, or build).\n" +
                "SVN will mark the conflict resolved without touching the file.");

            BindAsync(mineButton, r => r.ResolveSingleMine(_path));
            BindAsync(theirsButton, r => r.ResolveSingleTheirs(_path));

            if (resolvedButton != null)
                resolvedButton.interactable = true;

            BindAsync(resolvedButton, r => r.MarkSingleResolved(_path));
        }
        else if (type == ConflictType.Tree)
        {
            Show(treeMineButton);
            Show(treeTheirsButton);
            Show(treeBaseButton);
            Show(treeDeleteButton);

            SetTooltip(treeMineButton,
                "Keep YOUR local version.\n" +
                "Tries the standard SVN resolve first; if SVN rejects it,\n" +
                "falls back to a structural fix (revert + resolve working).\n" +
                "Does NOT touch the repository.");

            SetTooltip(treeTheirsButton,
                "Take the SERVER version.\n" +
                "Backs up local files, removes them, then updates from repository.\n" +
                "⚠ DESTRUCTIVE — discards local changes for this item!");

            SetTooltip(treeBaseButton,
                "Reset to BASE (common ancestor).\n" +
                "Reverts local changes and resolves.\n" +
                "Safe — does not delete anything from the repository.");

            SetTooltip(treeDeleteButton,
                "Remove unversioned obstruction files.\n" +
                "Backs up first, then schedules for deletion.\n" +
                "Use when local files block SVN operations.");

            BindAsync(treeMineButton, r => r.ResolveTreeMine(_path));
            BindAsync(treeTheirsButton, r => r.ResolveTreeTheirs(_path));
            BindAsync(treeBaseButton, r => r.ResolveTreeBase(_path));
            BindAsync(treeDeleteButton, r => r.DeleteObstruction(_path));
        }
    }

    private void BindAsync(Button button, Func<SVNResolve, Task> operation)
    {
        if (button == null || operation == null) return;

        string capturedPath = _path;
        button.onClick.AddListener(() => ExecuteLockedAsync(capturedPath, operation));
    }

    private async void ExecuteLockedAsync(string targetPath, Func<SVNResolve, Task> operation)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || string.IsNullOrEmpty(targetPath))
            return;

        if (Interlocked.CompareExchange(ref _actionInProgress, 1, 0) != 0)
            return;

        SetAllButtonsInteractable(false);

        try
        {
            SVNResolve resolveModule = SVNManager.Instance?.GetModule<SVNResolve>();
            if (resolveModule == null)
            {
                LogErrorSafe("[SVNConflictItem] SVNResolve module is not available.");
                return;
            }

            await operation(resolveModule).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
        finally
        {
            Interlocked.Exchange(ref _actionInProgress, 0);
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                RefreshInteractableStates();
        }
    }

    private void RefreshInteractableStates()
    {
        SetAllButtonsInteractable(true);
    }

    private void SetAllButtonsInteractable(bool interactable)
    {
        SetInteractable(mineButton, interactable);
        SetInteractable(theirsButton, interactable);
        SetInteractable(resolvedButton, interactable);
        SetInteractable(openButton, interactable);
        SetInteractable(treeMineButton, interactable);
        SetInteractable(treeTheirsButton, interactable);
        SetInteractable(treeBaseButton, interactable);
        SetInteractable(treeDeleteButton, interactable);
    }

    private static void SetInteractable(Button button, bool interactable)
    {
        if (button != null)
            button.interactable = interactable;
    }

    private void SetResolvedButtonLabel(string label)
    {
        if (resolvedButtonLabel != null)
            resolvedButtonLabel.text = label;
    }

    private static void SetTooltip(Button btn, string tooltip)
    {
        if (btn == null) return;

        SVNHoverHandler handler = btn.GetComponent<SVNHoverHandler>();
        if (handler == null)
            handler = btn.gameObject.AddComponent<SVNHoverHandler>();

        handler.TooltipText = tooltip;
    }

    private void ClearAllListeners()
    {
        ClearListeners(mineButton);
        ClearListeners(theirsButton);
        ClearListeners(resolvedButton);
        ClearListeners(openButton);
        ClearListeners(treeMineButton);
        ClearListeners(treeTheirsButton);
        ClearListeners(treeBaseButton);
        ClearListeners(treeDeleteButton);
    }

    private static void ClearListeners(Button button)
    {
        if (button == null) return;
        try { button.onClick.RemoveAllListeners(); }
        catch { }
    }

    private static void Hide(Button button)
    {
        if (button == null) return;
        button.gameObject.SetActive(false);
    }

    private static void Show(Button button)
    {
        if (button == null) return;
        button.gameObject.SetActive(true);
    }

    private static string SanitizeRichText(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        return input.Replace("<", string.Empty).Replace(">", string.Empty);
    }

    private static void LogErrorSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown) return;
        try { SVNLogBridge.LogError(message); }
        catch { }
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown) return;
        try { SVNLogBridge.LogException(ex); }
        catch { }
    }
}
