using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public sealed class FileSnapshotPanel : MonoBehaviour
{
    public static FileSnapshotPanel Instance { get; private set; }

    [SerializeField] private TextMeshProUGUI titleText;
    [SerializeField] private TMP_InputField descriptionInput;
    [SerializeField] private Transform listContainer;
    [SerializeField] private SnapshotRowController rowPrefab;
    [SerializeField] private Toggle backupBeforeRestoreToggle;
    [SerializeField] private Toggle includeSvnRevisionsToggle;
    [SerializeField] private Button saveSnapshotButton;
    [SerializeField] private Button openFolderButton;
    [SerializeField] private Button diffButton;
    [SerializeField] private Button blameButton;
    [SerializeField] private Button logButton;
    [SerializeField] private Button svnRevisionButton;
    [SerializeField] private Button propertiesButton;
    [SerializeField] private Button infoButton;
    [SerializeField] private Button diffHeadButton;
    [SerializeField] private Button updateFileButton;

    private FileSnapshotService _service;
    private string _boundWorkingDir;
    private string _boundProjectName;
    private SvnTreeElement _currentElement;
    private readonly List<SnapshotRowController> _spawnedRows = new();
    private CancellationTokenSource _listCts;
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

    private void OnDisable()
    {
        CancelListLoad();
    }

    private void OnDestroy()
    {
        CancelListLoad();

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

        if (svnRevisionButton != null)
            svnRevisionButton.onClick.RemoveListener(OnRestoreFromRevisionClicked);

        if (propertiesButton != null)
            propertiesButton.onClick.RemoveListener(OnPropertiesClicked);

        if (infoButton != null)
            infoButton.onClick.RemoveListener(OnInfoClicked);

        if (diffHeadButton != null)
            diffHeadButton.onClick.RemoveListener(OnDiffHeadClicked);

        if (updateFileButton != null)
            updateFileButton.onClick.RemoveListener(OnUpdateFileClicked);

        if (includeSvnRevisionsToggle != null)
            includeSvnRevisionsToggle.onValueChanged.RemoveListener(OnIncludeSvnRevisionsChanged);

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

            if (svnRevisionButton != null)
            {
                svnRevisionButton.onClick.RemoveListener(OnRestoreFromRevisionClicked);
                svnRevisionButton.onClick.AddListener(OnRestoreFromRevisionClicked);
                boundAny = true;
            }

            if (propertiesButton != null)
            {
                propertiesButton.onClick.RemoveListener(OnPropertiesClicked);
                propertiesButton.onClick.AddListener(OnPropertiesClicked);
                boundAny = true;
            }

            if (infoButton != null)
            {
                infoButton.onClick.RemoveListener(OnInfoClicked);
                infoButton.onClick.AddListener(OnInfoClicked);
                boundAny = true;
            }

            if (diffHeadButton != null)
            {
                diffHeadButton.onClick.RemoveListener(OnDiffHeadClicked);
                diffHeadButton.onClick.AddListener(OnDiffHeadClicked);
                boundAny = true;
            }

            if (updateFileButton != null)
            {
                updateFileButton.onClick.RemoveListener(OnUpdateFileClicked);
                updateFileButton.onClick.AddListener(OnUpdateFileClicked);
                boundAny = true;
            }

            if (backupBeforeRestoreToggle != null)
                backupBeforeRestoreToggle.isOn = true;

            if (includeSvnRevisionsToggle != null)
            {
                includeSvnRevisionsToggle.isOn = true;
                includeSvnRevisionsToggle.onValueChanged.RemoveListener(OnIncludeSvnRevisionsChanged);
                includeSvnRevisionsToggle.onValueChanged.AddListener(OnIncludeSvnRevisionsChanged);
                boundAny = true;
            }

            _listenersBound = boundAny;
        }

        EnsureServiceInitialized();
    }

    private void OnIncludeSvnRevisionsChanged(bool _) => RebuildList();

    private void CancelListLoad()
    {
        if (_listCts == null) return;
        try { _listCts.Cancel(); } catch { }
        _listCts.Dispose();
        _listCts = null;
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

    public void Hide()
    {
        CancelListLoad();
        gameObject.SetActive(false);
    }

    private void RebuildList()
    {
        CancelListLoad();

        foreach (var row in _spawnedRows)
        {
            if (row != null) Destroy(row.gameObject);
        }
        _spawnedRows.Clear();

        SvnTreeElement element = _currentElement;
        string targetPath = ResolveTargetFilePath(element);
        if (_service == null || string.IsNullOrEmpty(targetPath) || rowPrefab == null || listContainer == null)
            return;

        List<FileSnapshotEntry> localEntries = _service.GetSnapshots(targetPath);
        foreach (var entry in localEntries)
        {
            if (entry == null) continue;
            entry.Source = SnapshotSource.Local;
            SnapshotRowController row = Instantiate(rowPrefab, listContainer);
            row.Bind(entry, OnRestoreClicked, OnDeleteClicked, OnDiffClicked, canDiff: true);
            _spawnedRows.Add(row);
        }

        bool loadRevisions = includeSvnRevisionsToggle == null || includeSvnRevisionsToggle.isOn;
        string workingDir = SVNManager.Instance?.WorkingDir;
        if (!loadRevisions || string.IsNullOrWhiteSpace(workingDir))
            return;

        _listCts = new CancellationTokenSource();
        CancellationToken token = _listCts.Token;
        string relPath = ResolveRelativeTargetPath(SVNManager.Instance, targetPath);

        _ = LoadRevisionEntriesAsync(element, workingDir, targetPath, relPath, token);
    }

    private async Task LoadRevisionEntriesAsync(
        SvnTreeElement boundElement,
        string workingDir,
        string targetPath,
        string relativePath,
        CancellationToken token)
    {
        try
        {
            List<FileSnapshotEntry> revisions = await _service
                .GetSvnRevisionSnapshotsAsync(workingDir, relativePath, limit: 15, token: token)
                .ConfigureAwait(true);

            if (token.IsCancellationRequested || this == null || !gameObject.activeInHierarchy)
                return;

            if (_currentElement != boundElement || rowPrefab == null || listContainer == null)
                return;

            foreach (var revEntry in revisions)
            {
                if (revEntry == null) continue;
                revEntry.TargetFullPath = targetPath;
                revEntry.Source = SnapshotSource.SvnRevision;

                SnapshotRowController row = Instantiate(rowPrefab, listContainer);
                row.Bind(revEntry, OnRestoreClicked, onDelete: null, onDiff: OnDiffClicked, canDiff: true);
                _spawnedRows.Add(row);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                SVNLogBridge.LogWarning($"[Snapshot] SVN revision history unavailable: {ex.Message}");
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

    private void OpenRevisionPanelForCurrentFile()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Action aborted: no target file selected.");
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
            SVNLogBridge.LogWarning("[Snapshot] RevisionPanel not found in scene.");
        }
    }

    private void OnRestoreFromRevisionClicked() => OpenRevisionPanelForCurrentFile();

    private void OnPropertiesClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Properties aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        var propsModule = manager?.GetModule<SVNProperties>();
        if (propsModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNProperties module is not available.");
            return;
        }

        string relativePath = ResolveRelativeTargetPath(manager, targetPath);

        Hide();
        _ = LoadPropertiesSafelyAsync(propsModule, relativePath);
    }

    private static async Task LoadPropertiesSafelyAsync(
        SVNProperties propsModule,
        string relativePath)
    {
        try
        {
            await propsModule.ShowPropertiesInConsoleAsync(relativePath);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Properties failed for '{relativePath}': {ex.Message}");
        }
    }

    private void OnInfoClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Info aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        var infoModule = manager?.GetModule<SVNInfo>();
        if (infoModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNInfo module is not available.");
            return;
        }

        string relativePath = ResolveRelativeTargetPath(manager, targetPath);

        Hide();
        _ = LoadInfoSafelyAsync(infoModule, relativePath);
    }

    private static async Task LoadInfoSafelyAsync(
        SVNInfo infoModule,
        string relativePath)
    {
        try
        {
            await infoModule.ShowInfoInConsoleAsync(relativePath);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Info failed for '{relativePath}': {ex.Message}");
        }
    }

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

        var manager = SVNManager.Instance;
        var diffModule = manager?.GetModule<SVNDiff>();
        if (diffModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNDiff module is not available.");
            return;
        }

        if (entry.Source == SnapshotSource.SvnRevision && !string.IsNullOrWhiteSpace(entry.Revision))
        {
            _ = DiffRevisionAsync(manager, diffModule, targetPath, entry);
            return;
        }

        string snapDir = _service.GetFileSnapshotDirectory(targetPath);
        string snapPath = Path.Combine(snapDir, entry.StoredFileName);
        if (!File.Exists(snapPath))
        {
            SVNLogBridge.LogError($"[Snapshot] Snapshot file missing: {snapPath}");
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

    private async Task DiffRevisionAsync(
        SVNManager manager,
        SVNDiff diffModule,
        string targetPath,
        FileSnapshotEntry entry)
    {
        try
        {
            string workingDir = manager?.WorkingDir;
            string relPath = ResolveRelativeTargetPath(manager, targetPath);
            string revFilePath = await _service.MaterializeRevisionToTempAsync(workingDir, relPath, entry.Revision);

            if (SVNUI.Instance?.DiffTargetFileInput != null)
                SVNUI.Instance.DiffTargetFileInput.text = targetPath;

            diffModule.SetSnapshotDiffContext(targetPath);
            ShowDiffWindowInApp(manager);
            DiffPanel.GetOrFind()?.SyncSnapshotButtonState();
            Hide();

            await diffModule.ShowFileDiffAsync(
                revFilePath,
                targetPath,
                $"r{entry.Revision} ({entry.CreatedAtIso})",
                openExternal: true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Revision diff failed for r{entry.Revision}: {ex.Message}");
        }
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

        if (entry.Source == SnapshotSource.SvnRevision)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVN revisions cannot be deleted locally.");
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

        bool makeBackup = backupBeforeRestoreToggle == null || backupBeforeRestoreToggle.isOn;

        if (entry.Source == SnapshotSource.SvnRevision && !string.IsNullOrWhiteSpace(entry.Revision))
        {
            _ = RestoreRevisionAsync(targetPath, entry, makeBackup);
            return;
        }

        string snapDir = _service.GetFileSnapshotDirectory(targetPath);
        string snapPath = Path.Combine(snapDir, entry.StoredFileName);

        if (!_service.RestoreSnapshot(snapPath, targetPath, makeBackup, out string backupPath, out string error))
        {
            SVNLogBridge.LogError($"Snapshot restore failed: {error}");
            return;
        }

        if (!string.IsNullOrEmpty(backupPath))
            SVNLogBridge.LogLine($"<color={SVNColors.Dim}>Pre-restore backup:</color> {backupPath}");

        SVNLogBridge.LogLine($"<color={SVNColors.Header}>Snapshot restored:</color> {_currentElement.Name} ({entry.CreatedAtIso})");

        var manager = SVNManager.Instance;
        if (manager != null)
        {
            manager.DiskChangesDetected = true;
            _ = manager.RefreshStatus(force: true);
        }

        Hide();
    }

    private async Task RestoreRevisionAsync(string targetPath, FileSnapshotEntry entry, bool makeBackup)
    {
        try
        {
            var manager = SVNManager.Instance;
            string workingDir = manager?.WorkingDir;
            string relPath = ResolveRelativeTargetPath(manager, targetPath);

            string revFilePath = await _service.MaterializeRevisionToTempAsync(workingDir, relPath, entry.Revision);

            if (!_service.RestoreSnapshot(revFilePath, targetPath, makeBackup, out string backupPath, out string error))
            {
                SVNLogBridge.LogError($"Revision restore failed (r{entry.Revision}): {error}");
                return;
            }

            if (!string.IsNullOrEmpty(backupPath))
                SVNLogBridge.LogLine($"<color={SVNColors.Dim}>Pre-restore backup:</color> {backupPath}");

            SVNLogBridge.LogLine($"<color={SVNColors.Header}>Restored from SVN r{entry.Revision}:</color> {_currentElement.Name} ({entry.CreatedAtIso})");

            if (manager != null)
            {
                manager.DiskChangesDetected = true;
                _ = manager.RefreshStatus(force: true);
            }

            Hide();
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"Revision restore failed (r{entry.Revision}): {ex.Message}");
        }
    }

    private void OnOpenSnapshotFolderClicked()
    {
        EnsureInitialized();

        string dir = Application.persistentDataPath;
        if (string.IsNullOrWhiteSpace(dir))
        {
            SVNLogBridge.LogWarning("[Snapshot] Cannot open folder: persistent data path is empty.");
            return;
        }

        Directory.CreateDirectory(dir);

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.GetFullPath(dir),
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Failed to open folder '{dir}': {ex.Message}");
        }
    }

    private void OnDiffHeadClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Diff vs HEAD aborted: no target file selected.");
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

        var diffConsole = SVNUI.Instance?.DiffConsoleText;
        if (diffConsole != null)
            diffConsole.text = $"<color=#00D0FF>Loading SVN diff vs HEAD...</color> {svnRelativePath}";

        _ = LoadDiffHeadSafelyAsync(diffModule, svnRelativePath);
    }

    private static async Task LoadDiffHeadSafelyAsync(SVNDiff diffModule, string relativePath)
    {
        try
        {
            await diffModule.ShowDiffAgainstHeadAsync(relativePath);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Diff vs HEAD failed for '{relativePath}': {ex.Message}");
        }
    }

    private void OnUpdateFileClicked()
    {
        EnsureInitialized();

        string targetPath = ResolveTargetFilePath(_currentElement);
        if (string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Update file aborted: no target file selected.");
            return;
        }

        var manager = SVNManager.Instance;
        var updateModule = manager?.GetModule<SVNUpdate>();
        if (updateModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNUpdate module is not available.");
            return;
        }

        string relativePath = ResolveRelativeTargetPath(manager, targetPath);

        Hide();
        _ = UpdateFileSafelyAsync(updateModule, relativePath);
    }

    private static async Task UpdateFileSafelyAsync(SVNUpdate updateModule, string relativePath)
    {
        try
        {
            await updateModule.UpdateSingleFileAsync(relativePath);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError($"[Snapshot] Update file failed for '{relativePath}': {ex.Message}");
        }
    }
}
