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
    private bool _canDiff = true;
    private bool _interactable = true;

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
        _canDiff = canDiff;

        bool isSvnRevision = entry != null && entry.Source == SnapshotSource.SvnRevision;

        // Entry data comes from disk, commit messages and file names.
        // It must never be interpreted as TMP rich text.
        SetPlainText(dateText, entry?.CreatedAtIso);
        SetPlainText(descText, entry?.Description);

        if (entry == null)
        {
            SetPlainText(sizeText, string.Empty);
            SetPlainText(sourceBadgeText, string.Empty);
        }
        else if (isSvnRevision)
        {
            string revision = string.IsNullOrWhiteSpace(entry.Revision)
                ? string.Empty
                : entry.Revision.Trim();

            SetPlainText(sizeText, revision.Length > 0 ? "r" + revision : "SVN");
            SetPlainText(sourceBadgeText, revision.Length > 0 ? "SVN r" + revision : "SVN");
        }
        else
        {
            SetPlainText(sizeText, entry.SizeBytes >= 0 ? FormatBytes(entry.SizeBytes) : string.Empty);
            SetPlainText(
                sourceBadgeText,
                entry.IsPreRestoreBackup ? "BACKUP" : "LOCAL");
        }

        BindButton(rowButton, HandleSelectClick);
        BindButton(diffButton, HandleDiffClick);
        BindButton(deleteButton, HandleDeleteClick);

        RefreshInteractable();
    }

    public void SetInteractable(bool interactable)
    {
        _interactable = interactable;
        RefreshInteractable();
    }

    private void RefreshInteractable()
    {
        bool hasEntry = _entry != null;
        bool isSvnRevision = hasEntry && _entry.Source == SnapshotSource.SvnRevision;

        if (rowButton != null)
            rowButton.interactable = _interactable && hasEntry && _onSelect != null;

        if (diffButton != null)
            diffButton.interactable = _interactable && hasEntry && _canDiff && _onDiff != null;

        if (deleteButton != null)
            deleteButton.interactable = _interactable && hasEntry && !isSvnRevision && _onDelete != null;
    }

    private static void BindButton(Button button, UnityEngine.Events.UnityAction handler)
    {
        if (button == null || handler == null)
            return;

        button.onClick.RemoveListener(handler);
        button.onClick.AddListener(handler);
    }

    private static void SetPlainText(TextMeshProUGUI text, string value)
    {
        if (text == null)
            return;

        text.richText = false;
        text.text = value ?? string.Empty;
    }

    private void HandleSelectClick()
    {
        if (_interactable && _entry != null)
            _onSelect?.Invoke(_entry);
    }

    private void HandleDiffClick()
    {
        if (_interactable && _entry != null)
            _onDiff?.Invoke(_entry);
    }

    private void HandleDeleteClick()
    {
        if (_interactable && _entry != null && _entry.Source != SnapshotSource.SvnRevision)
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
        if (bytes < 0) return string.Empty;
        if (bytes < 1024) return bytes.ToString(CultureInfo.InvariantCulture) + " B";

        double value = bytes;
        string[] units = { "KB", "MB", "GB", "TB" };

        foreach (string unit in units)
        {
            value /= 1024.0;
            if (value < 1024.0 || unit == "TB")
                return value.ToString("0.1", CultureInfo.InvariantCulture) + " " + unit;
        }

        return string.Empty;
    }
}
