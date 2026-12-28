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
    [SerializeField] private TextMeshProUGUI sourceBadgeText;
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

        bool isSvnRevision = entry != null && entry.Source == SnapshotSource.SvnRevision;

        if (dateText != null)
            dateText.text = entry != null ? EscapeTmp(entry.CreatedAtIso) : string.Empty;

        if (descText != null)
            descText.text = entry != null ? EscapeTmp(entry.Description) : string.Empty;

        if (sizeText != null)
        {
            if (entry == null)
                sizeText.text = string.Empty;
            else if (isSvnRevision || entry.SizeBytes < 0)
                sizeText.text = !string.IsNullOrWhiteSpace(entry.Revision) ? $"r{entry.Revision}" : "SVN";
            else
                sizeText.text = FormatBytes(entry.SizeBytes);
        }

        if (sourceBadgeText != null)
        {
            if (entry == null)
                sourceBadgeText.text = string.Empty;
            else if (isSvnRevision)
                sourceBadgeText.text = string.IsNullOrWhiteSpace(entry.Revision) ? "SVN" : $"SVN r{entry.Revision}";
            else
                sourceBadgeText.text = "LOCAL";
        }

        if (rowButton != null)
        {
            rowButton.onClick.RemoveListener(HandleSelectClick);
            rowButton.onClick.AddListener(HandleSelectClick);
            rowButton.interactable = _entry != null && _onSelect != null;
        }

        if (diffButton != null)
        {
            diffButton.onClick.RemoveListener(HandleDiffClick);
            diffButton.onClick.AddListener(HandleDiffClick);
            diffButton.interactable = _entry != null && canDiff && _onDiff != null;
        }

        if (deleteButton != null)
        {
            deleteButton.onClick.RemoveListener(HandleDeleteClick);
            deleteButton.onClick.AddListener(HandleDeleteClick);
            deleteButton.interactable = _entry != null && !isSvnRevision && _onDelete != null;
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
        if (_entry != null && _entry.Source != SnapshotSource.SvnRevision)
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

    private static string EscapeTmp(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        if (text.IndexOf('<') < 0 && text.IndexOf('>') < 0)
            return text;

        return text.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return string.Empty;
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb.ToString("0.1", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        return $"{mb.ToString("0.1", CultureInfo.InvariantCulture)} MB";
    }
}