using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public sealed class FileSnapshotPanel : MonoBehaviour
{
    public static FileSnapshotPanel Instance { get; private set; }

    [SerializeField] private TextMeshProUGUI titleText;
    [SerializeField] private TMP_InputField descriptionInput;
    [SerializeField] private Button saveSnapshotButton;
    [SerializeField] private Button openFolderButton;
    [SerializeField] private Button diffButton;
    [SerializeField] private Button blameButton;
    [SerializeField] private Button logButton;
    [SerializeField] private Button restoreRevisionButton;
    [SerializeField] private Button extractRevisionButton;
    [SerializeField] private Transform listContainer;
    [SerializeField] private SnapshotRowController rowPrefab;
    [SerializeField] private Toggle backupBeforeRestoreToggle;

    private FileSnapshotService _service;
    private string _boundWorkingDir;
    private string _boundProjectName;
    private SvnTreeElement _currentElement;
    private readonly List<SnapshotRowController> _spawnedRows = new();
    private bool _listenersBound;

    public static FileSnapshotPanel GetOrFind()
    {
        if (Instance != null)
            return Instance;

        FileSnapshotPanel found = FindFirstObjectByType<FileSnapshotPanel>(FindObjectsInactive.Include);
        if (found != null)
        {
            Instance = found;
            found.EnsureInitialized();
        }
        return Instance;
    }

    private void Awake()
    {
        Instance = this;
        EnsureInitialized();
    }

    private void OnEnable()
    {
        Instance = this;
        EnsureInitialized();
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;

        if (saveSnapshotButton != null)
            saveSnapshotButton.onClick.RemoveListener(OnSaveSnapshotClicked);

        if (openFolderButton != null)
            openFolderButton.onClick.RemoveListener(OnOpenSnapshotFolderClicked);

        if (diffButton != null)
            diffButton.onClick.RemoveListener(OnDiffWorkingFileClicked);

        if (blameButton != null)
            blameButton.onClick.RemoveListener(OnBlameWorkingFileClicked);

        if (logButton != null)
            logButton.onClick.RemoveListener(OnLogWorkingFileClicked);

        if (restoreRevisionButton != null)
            restoreRevisionButton.onClick.RemoveListener(OnRestoreFromRevisionClicked);

        if (extractRevisionButton != null)
            extractRevisionButton.onClick.RemoveListener(OnExtractFromRevisionClicked);

        _listenersBound = false;
    }

    public void EnsureInitialized()
    {
        if (!_listenersBound)
        {
            bool boundAny = false;

            if (saveSnapshotButton != null)
            {
                saveSnapshotButton.onClick.RemoveListener(OnSaveSnapshotClicked);
                saveSnapshotButton.onClick.AddListener(OnSaveSnapshotClicked);
                boundAny = true;
            }

            if (openFolderButton != null)
            {
                openFolderButton.onClick.RemoveListener(OnOpenSnapshotFolderClicked);
                openFolderButton.onClick.AddListener(OnOpenSnapshotFolderClicked);
                boundAny = true;
            }

            if (diffButton != null)
            {
                diffButton.onClick.RemoveListener(OnDiffWorkingFileClicked);
                diffButton.onClick.AddListener(OnDiffWorkingFileClicked);
                boundAny = true;
            }

            if (blameButton != null)
            {
                blameButton.onClick.RemoveListener(OnBlameWorkingFileClicked);
                blameButton.onClick.AddListener(OnBlameWorkingFileClicked);
                boundAny = true;
            }

            if (logButton != null)
            {
                logButton.onClick.RemoveListener(OnLogWorkingFileClicked);
                logButton.onClick.AddListener(OnLogWorkingFileClicked);
                boundAny = true;
            }

            if (restoreRevisionButton != null)
            {
                restoreRevisionButton.onClick.RemoveListener(OnRestoreFromRevisionClicked);
                restoreRevisionButton.onClick.AddListener(OnRestoreFromRevisionClicked);
                boundAny = true;
            }

            if (extractRevisionButton != null)
            {
                extractRevisionButton.onClick.RemoveListener(OnExtractFromRevisionClicked);
                extractRevisionButton.onClick.AddListener(OnExtractFromRevisionClicked);
                boundAny = true;
            }

            if (backupBeforeRestoreToggle != null)
                backupBeforeRestoreToggle.isOn = true;

            _listenersBound = boundAny;
        }

        EnsureServiceInitialized();
    }

    private void EnsureServiceInitialized()
    {
        var manager = SVNManager.Instance;
        string workingDir = manager?.WorkingDir ?? string.Empty;

        string projectName = manager?.CurrentProject?.projectName;
        if (string.IsNullOrWhiteSpace(projectName) && !string.IsNullOrWhiteSpace(workingDir))
            projectName = Path.GetFileName(workingDir.TrimEnd('\\', '/'));

        if (string.IsNullOrWhiteSpace(projectName))
            projectName = "UnknownProject";

        if (_service == null ||
            !string.Equals(_boundWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_boundProjectName, projectName, StringComparison.OrdinalIgnoreCase))
        {
            _boundWorkingDir = workingDir;
            _boundProjectName = projectName;
            _service = new FileSnapshotService(workingDir, Application.persistentDataPath, projectName);
        }
    }

    private string ResolveTargetFilePath(SvnTreeElement element)
    {
        if (element == null || string.IsNullOrWhiteSpace(element.FullPath))
            return string.Empty;

        string raw = element.FullPath.Trim();

        if (Path.IsPathRooted(raw))
        {
            string fullRooted = Path.GetFullPath(raw);
            if (File.Exists(fullRooted))
                return fullRooted;
        }

        string trimmedRel = raw.TrimStart('.', '/', '\\');
        string workingDir = SVNManager.Instance?.WorkingDir;

        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            string combined = Path.GetFullPath(Path.Combine(workingDir, trimmedRel));
            if (File.Exists(combined))
                return combined;

            string workName = Path.GetFileName(workingDir.TrimEnd('\\', '/'));
            string normalizedRel = trimmedRel.Replace('\\', '/');
            if (!string.IsNullOrEmpty(workName) &&
                normalizedRel.StartsWith(workName + "/", StringComparison.OrdinalIgnoreCase))
            {
                string withoutPrefix = normalizedRel.Substring(workName.Length + 1);
                string alt = Path.GetFullPath(Path.Combine(workingDir, withoutPrefix));
                if (File.Exists(alt))
                    return alt;
            }

            return combined;
        }

        return Path.GetFullPath(trimmedRel);
    }

    public void OpenForElement(SvnTreeElement element, Vector2? screenPos = null)
    {
        if (element == null || element.IsFolder) return;

        gameObject.SetActive(true);
        EnsureInitialized();

        _currentElement = element;

        if (titleText != null)
            titleText.text = $"Snapshots: {element.Name}";

        if (descriptionInput != null)
            descriptionInput.text = string.Empty;

        CenterOnParent();
        RebuildList();
    }

    private void CenterOnParent()
    {
        if (transform is not RectTransform rt) return;

        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.localPosition = new Vector3(0f, 0f, rt.localPosition.z);
    }

    public void Hide() => gameObject.SetActive(false);

    private void RebuildList()
    {
        foreach (var row in _spawnedRows)
        {
            if (row != null) Destroy(row.gameObject);
        }
        _spawnedRows.Clear();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (_service == null || string.IsNullOrEmpty(targetPath) || rowPrefab == null || listContainer == null)
            return;

        List<FileSnapshotEntry> entries = _service.GetSnapshots(targetPath);
        foreach (var entry in entries)
        {
            SnapshotRowController row = Instantiate(rowPrefab, listContainer);
            row.Bind(entry, OnRestoreClicked, OnDeleteClicked, OnDiffClicked);
            _spawnedRows.Add(row);
        }
    }

    private string ResolveRelativeTargetPath(SVNManager manager, string targetPath)
    {
        string relativePath = _currentElement?.FullPath;
        string workingDir = manager?.WorkingDir;

        if (string.IsNullOrWhiteSpace(relativePath) ||
            (!string.IsNullOrWhiteSpace(workingDir) &&
             !SVNShared.TryGetRelativePath(workingDir, targetPath, out relativePath)))
        {
            relativePath = targetPath;
        }

        return relativePath;
    }

    private void OpenRevisionPanelForCurrentFile(string actionLabel)
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning($"[Snapshot] {actionLabel} aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        string relativePath = ResolveRelativeTargetPath(manager, targetPath);

        Hide();

        var revModule = manager?.GetModule<SVNRevision>();
        if (revModule != null)
        {
            revModule.OpenRevisionForPath(relativePath, revision: string.Empty, focusRevisionInput: true);
            return;
        }

        var revPanel = FindFirstObjectByType<RevisionPanel>(FindObjectsInactive.Include);
        if (revPanel != null)
        {
            ActivateHierarchy(revPanel.transform);
            revPanel.transform.SetAsLastSibling();
            revPanel.ShowForPath(relativePath, revision: string.Empty, focusRevisionInput: true);
        }
        else
        {
            SVNLogBridge.LogWarning($"[Snapshot] {actionLabel}: RevisionPanel not found in scene.");
        }
    }

    private void OnRestoreFromRevisionClicked() => OpenRevisionPanelForCurrentFile("Restore from revision");

    private void OnExtractFromRevisionClicked() => OpenRevisionPanelForCurrentFile("Extract from revision");

    private void OnLogWorkingFileClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Log aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        var logModule = manager?.GetModule<SVNLog>();
        if (logModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNLog module is not available.");
            return;
        }

        string relativePath = ResolveRelativeTargetPath(manager, targetPath);

        Hide();
        logModule.OpenLogForPath(relativePath);
    }

    private void OnBlameWorkingFileClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Blame aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        var blameModule = manager?.GetModule<SVNBlame>();
        if (blameModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNBlame module is not available.");
            return;
        }

        string svnRelativePath = ResolveRelativeTargetPath(manager, targetPath);

        if (SVNUI.Instance?.BlameTargetFileInput != null)
            SVNUI.Instance.BlameTargetFileInput.text = svnRelativePath;

        SvnTreeElement elementForPanel = _currentElement ?? new SvnTreeElement
        {
            FullPath = svnRelativePath,
            Name = Path.GetFileName(targetPath),
            IsFolder = false
        };

        Hide();

        var blamePanel = FindFirstObjectByType<BlamePanel>(FindObjectsInactive.Include);
        if (blamePanel != null)
        {
            ActivateHierarchy(blamePanel.transform);
            blamePanel.transform.SetAsLastSibling();
            blamePanel.OpenForSnapshotElement(elementForPanel, runImmediately: false);
        }
        else
        {
            ShowBlameWindowInApp(manager);
        }

        _ = blameModule.ShowBlame(svnRelativePath);
    }

    private static void ActivateHierarchy(Transform target)
    {
        Transform current = target;
        Canvas rootCanvas = target.GetComponentInParent<Canvas>();
        Transform stopAt = rootCanvas != null ? rootCanvas.transform : null;

        while (current != null && current != stopAt)
        {
            if (!current.gameObject.activeSelf)
                current.gameObject.SetActive(true);
            current = current.parent;
        }
    }

    private static void ShowBlameWindowInApp(SVNManager manager)
    {
        var blamePanel = FindFirstObjectByType<BlamePanel>(FindObjectsInactive.Include);
        if (blamePanel != null)
        {
            blamePanel.gameObject.SetActive(true);
            blamePanel.transform.SetAsLastSibling();
        }

        if (manager?.PanelHandler != null)
        {
            var panelHandler = manager.PanelHandler;
            var method = panelHandler.GetType().GetMethod("Button_OpenBlame",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            method?.Invoke(panelHandler, null);
        }
    }

    private void OnDiffWorkingFileClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Diff aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        var diffModule = manager?.GetModule<SVNDiff>();
        if (diffModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNDiff module is not available.");
            return;
        }

        string svnRelativePath = ResolveRelativeTargetPath(manager, targetPath);

        if (SVNUI.Instance?.DiffTargetFileInput != null)
            SVNUI.Instance.DiffTargetFileInput.text = svnRelativePath;

        diffModule.SetDiffTargetPath(svnRelativePath);

        ShowDiffWindowInApp(manager);
        DiffPanel.GetOrFind()?.SyncSnapshotButtonState();
        Hide();

        _ = diffModule.ShowDiff(svnRelativePath);
    }

    private void OnDiffClicked(FileSnapshotEntry entry)
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath) || entry == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] Diff aborted: missing target file or entry.");
            return;
        }

        string snapDir = _service.GetFileSnapshotDirectory(targetPath);
        string snapPath = Path.Combine(snapDir, entry.StoredFileName);
        if (!File.Exists(snapPath))
        {
            SVNLogBridge.LogError($"[Snapshot] Snapshot file missing: {snapPath}");
            return;
        }

        var manager = SVNManager.Instance;
        var diffModule = manager?.GetModule<SVNDiff>();
        if (diffModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNDiff module is not available.");
            return;
        }

        if (SVNUI.Instance?.DiffTargetFileInput != null)
            SVNUI.Instance.DiffTargetFileInput.text = targetPath;

        diffModule.SetSnapshotDiffContext(targetPath);
        ShowDiffWindowInApp(manager);
        DiffPanel.GetOrFind()?.SyncSnapshotButtonState();
        Hide();

        _ = diffModule.ShowFileDiffAsync(snapPath, targetPath, entry.CreatedAtIso, openExternal: true);
    }

    private static void ShowDiffWindowInApp(SVNManager manager)
    {
        var diffPanel = DiffPanel.GetOrFind();
        if (diffPanel != null)
        {
            diffPanel.gameObject.SetActive(true);
            diffPanel.transform.SetAsLastSibling();
        }

        var diffConsole = SVNUI.Instance?.DiffConsoleText;
        if (diffConsole != null)
        {
            Transform current = diffConsole.transform;
            Canvas rootCanvas = diffConsole.GetComponentInParent<Canvas>();
            Transform stopAt = rootCanvas != null ? rootCanvas.transform : null;

            while (current != null && current != stopAt)
            {
                if (!current.gameObject.activeSelf)
                    current.gameObject.SetActive(true);
                current = current.parent;
            }

            if (diffPanel == null && current != null)
                current.SetAsLastSibling();
        }

        if (manager?.PanelHandler != null)
        {
            var panelHandler = manager.PanelHandler;
            var method = panelHandler.GetType().GetMethod("ShowDiffPanel",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            method?.Invoke(panelHandler, null);
        }
    }

    private void OnDeleteClicked(FileSnapshotEntry entry)
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath) || entry == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] Delete aborted: missing target file or entry.");
            return;
        }

        try
        {
            bool removed = _service.DeleteSnapshot(targetPath, entry.Id);
            if (removed)
            {
                SVNLogBridge.LogLine($"<color={SVNColors.Warning}>Snapshot deleted:</color> {entry.StoredFileName}");
                RebuildList();
            }
            else
            {
                SVNLogBridge.LogWarning($"[Snapshot] Snapshot not found: {entry.Id}");
            }
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"Snapshot delete failed: {ex.Message}");
        }
    }

    private void OnSaveSnapshotClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath) || !File.Exists(targetPath))
        {
            SVNLogBridge.LogError(
                $"Snapshot save failed: Target file does not exist. raw='{_currentElement?.FullPath}', resolved='{targetPath}', workingDir='{SVNManager.Instance?.WorkingDir}'"
            );
            return;
        }

        try
        {
            string desc = descriptionInput != null ? descriptionInput.text : string.Empty;
            var created = _service.CreateSnapshot(targetPath, desc);
            SVNLogBridge.LogLine($"<color={SVNColors.Success}>Snapshot saved:</color> {created.StoredFileName}");
            if (descriptionInput != null) descriptionInput.text = string.Empty;
            RebuildList();
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"Snapshot save failed: {ex.Message}");
        }
    }

    private void OnRestoreClicked(FileSnapshotEntry entry)
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath) || entry == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] Restore aborted: missing target file or entry.");
            return;
        }

        try
        {
            bool makeBackup = backupBeforeRestoreToggle == null || backupBeforeRestoreToggle.isOn;
            _service.RestoreSnapshot(targetPath, entry.Id, makeBackup);

            SVNLogBridge.LogLine($"<color={SVNColors.Header}>Snapshot restored:</color> {_currentElement.Name} ({entry.CreatedAtIso})");

            var manager = SVNManager.Instance;
            if (manager != null)
            {
                manager.DiskChangesDetected = true;
                _ = manager.RefreshStatus(force: true);
            }

            Hide();
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"Snapshot restore failed: {ex.Message}");
        }
    }

    private void OnOpenSnapshotFolderClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Cannot open folder: no target file selected.");
            return;
        }

        string dir = _service.GetFileSnapshotDirectory(targetPath);
        Directory.CreateDirectory(dir);

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = dir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Failed to open folder '{dir}': {ex.Message}");
        }
    }
}
