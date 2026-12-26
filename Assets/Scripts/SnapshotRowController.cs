using System;
using System.Globalization;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public sealed class SnapshotRowController : MonoBehaviour
{
    [SerializeField] private TextMeshProUGUI dateText;
    [SerializeField] private TextMeshProUGUI descText;
    [SerializeField] private TextMeshProUGUI sizeText;
    [SerializeField] private Button rowButton;
    [SerializeField] private Button diffButton;
    [SerializeField] private Button deleteButton;

    private FileSnapshotEntry _entry;
    private Action<FileSnapshotEntry> _onSelect;
    private Action<FileSnapshotEntry> _onDelete;
    private Action<FileSnapshotEntry> _onDiff;

    public void Bind(
        FileSnapshotEntry entry,
        Action<FileSnapshotEntry> onSelect,
        Action<FileSnapshotEntry> onDelete,
        Action<FileSnapshotEntry> onDiff = null,
        bool canDiff = true)
    {
        _entry = entry;
        _onSelect = onSelect;
        _onDelete = onDelete;
        _onDiff = onDiff;

        if (dateText != null)
            dateText.text = entry != null ? entry.CreatedAtIso : string.Empty;

        if (descText != null)
            descText.text = entry != null ? entry.Description : string.Empty;

        if (sizeText != null)
            sizeText.text = entry != null ? FormatBytes(entry.SizeBytes) : string.Empty;

        if (rowButton != null)
        {
            rowButton.onClick.RemoveListener(HandleSelectClick);
            rowButton.onClick.AddListener(HandleSelectClick);
        }

        if (diffButton != null)
        {
            diffButton.onClick.RemoveListener(HandleDiffClick);
            diffButton.onClick.AddListener(HandleDiffClick);
            diffButton.interactable = canDiff && _onDiff != null;
        }

        if (deleteButton != null)
        {
            deleteButton.onClick.RemoveListener(HandleDeleteClick);
            deleteButton.onClick.AddListener(HandleDeleteClick);
        }
    }

    private void HandleSelectClick()
    {
        if (_entry != null)
            _onSelect?.Invoke(_entry);
    }

    private void HandleDiffClick()
    {
        if (_entry != null)
            _onDiff?.Invoke(_entry);
    }

    private void HandleDeleteClick()
    {
        if (_entry != null)
            _onDelete?.Invoke(_entry);
    }

    private void OnDestroy()
    {
        if (rowButton != null)
            rowButton.onClick.RemoveListener(HandleSelectClick);

        if (diffButton != null)
            diffButton.onClick.RemoveListener(HandleDiffClick);

        if (deleteButton != null)
            deleteButton.onClick.RemoveListener(HandleDeleteClick);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb.ToString("0.1", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        return $"{mb.ToString("0.1", CultureInfo.InvariantCulture)} MB";
    }
}
