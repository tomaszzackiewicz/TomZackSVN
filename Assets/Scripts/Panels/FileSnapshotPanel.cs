using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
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
    private string _currentWorkingDir;
    private string _currentProjectName;

    private readonly List<SnapshotRowController> _spawnedRows = new List<SnapshotRowController>();
    private List<FileSnapshotEntry> _localEntries = new List<FileSnapshotEntry>();
    private List<FileSnapshotEntry> _revisionEntries = new List<FileSnapshotEntry>();

    private CancellationTokenSource _listCts;
    private readonly List<CancellationTokenSource> _retiredListCts =
        new List<CancellationTokenSource>();
    private CancellationTokenSource _operationCts;

    private readonly HashSet<Button> _boundButtons = new HashSet<Button>();
    private bool _includeToggleBound;
    private bool _defaultsApplied;
    private bool _isBusy;

    private string _pendingAction;
    private string _pendingEntryId;
    private string _pendingTargetPath;

    private sealed class PanelContext
    {
        public SVNManager Manager;
        public string WorkingDir;
        public string ProjectName;
        public FileSnapshotService Service;
        public SvnTreeElement Element;
        public string ElementName;
        public string TargetPath;
        public string RelativePath;
    }

    public static FileSnapshotPanel GetOrFind()
    {
        if (Instance != null)
            return Instance;

        FileSnapshotPanel found =
            FindFirstObjectByType<FileSnapshotPanel>(FindObjectsInactive.Include);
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
        ClearPendingConfirmation();
    }

    private void OnDestroy()
    {
        CancelListLoad();

        try { _operationCts?.Cancel(); } catch { }
        _operationCts?.Dispose();
        _operationCts = null;

        foreach (CancellationTokenSource cts in _retiredListCts)
        {
            try { cts.Dispose(); } catch { }
        }
        _retiredListCts.Clear();

        if (Instance == this)
            Instance = null;

        RemoveButtonListener(saveSnapshotButton, OnSaveSnapshotClicked);
        RemoveButtonListener(openFolderButton, OnOpenSnapshotFolderClicked);
        RemoveButtonListener(diffButton, OnDiffWorkingFileClicked);
        RemoveButtonListener(blameButton, OnBlameWorkingFileClicked);
        RemoveButtonListener(logButton, OnLogWorkingFileClicked);
        RemoveButtonListener(svnRevisionButton, OnRestoreFromRevisionClicked);
        RemoveButtonListener(propertiesButton, OnPropertiesClicked);
        RemoveButtonListener(infoButton, OnInfoClicked);
        RemoveButtonListener(diffHeadButton, OnDiffHeadClicked);
        RemoveButtonListener(updateFileButton, OnUpdateFileClicked);

        if (includeSvnRevisionsToggle != null)
            includeSvnRevisionsToggle.onValueChanged.RemoveListener(OnIncludeSvnRevisionsChanged);

        _boundButtons.Clear();
        _includeToggleBound = false;
    }

    public void EnsureInitialized()
    {
        EnsureListeners();

        if (_operationCts == null)
            _operationCts = new CancellationTokenSource();

        // Do not silently rebind the service to another project while the
        // panel still shows an element from the previous project.
        if (_currentElement == null)
        {
            SVNManager manager = SVNManager.Instance;
            string workingDir = manager?.WorkingDir;
            if (!string.IsNullOrWhiteSpace(workingDir))
                EnsureServiceFor(workingDir, ResolveProjectName(manager, workingDir));
        }
    }

    private void EnsureListeners()
    {
        BindButton(saveSnapshotButton, OnSaveSnapshotClicked);
        BindButton(openFolderButton, OnOpenSnapshotFolderClicked);
        BindButton(diffButton, OnDiffWorkingFileClicked);
        BindButton(blameButton, OnBlameWorkingFileClicked);
        BindButton(logButton, OnLogWorkingFileClicked);
        BindButton(svnRevisionButton, OnRestoreFromRevisionClicked);
        BindButton(propertiesButton, OnPropertiesClicked);
        BindButton(infoButton, OnInfoClicked);
        BindButton(diffHeadButton, OnDiffHeadClicked);
        BindButton(updateFileButton, OnUpdateFileClicked);

        if (!_defaultsApplied)
        {
            if (backupBeforeRestoreToggle != null)
                backupBeforeRestoreToggle.isOn = true;
            if (includeSvnRevisionsToggle != null)
                includeSvnRevisionsToggle.isOn = true;
            _defaultsApplied = true;
        }

        if (includeSvnRevisionsToggle != null && !_includeToggleBound)
        {
            includeSvnRevisionsToggle.onValueChanged.RemoveListener(OnIncludeSvnRevisionsChanged);
            includeSvnRevisionsToggle.onValueChanged.AddListener(OnIncludeSvnRevisionsChanged);
            _includeToggleBound = true;
        }
    }

    private void BindButton(Button button, UnityAction handler)
    {
        if (button == null || handler == null || _boundButtons.Contains(button))
            return;

        button.onClick.RemoveListener(handler);
        button.onClick.AddListener(handler);
        _boundButtons.Add(button);
    }

    private static void RemoveButtonListener(Button button, UnityAction handler)
    {
        if (button != null && handler != null)
            button.onClick.RemoveListener(handler);
    }

    private void OnIncludeSvnRevisionsChanged(bool _)
    {
        if (_currentElement != null && gameObject.activeInHierarchy && !_isBusy)
            RebuildList();
    }

    private void CancelListLoad()
    {
        if (_listCts == null)
            return;

        try { _listCts.Cancel(); } catch { }

        // Do not dispose immediately: the token may still be registered
        // inside SvnRunner. Retired sources are disposed in OnDestroy.
        _retiredListCts.Add(_listCts);
        _listCts = null;
    }

    private static string ResolveProjectName(SVNManager manager, string workingDir)
    {
        string projectName = manager?.CurrentProject?.projectName;
        if (string.IsNullOrWhiteSpace(projectName) && !string.IsNullOrWhiteSpace(workingDir))
            projectName = Path.GetFileName(workingDir.TrimEnd('\\', '/'));
        return string.IsNullOrWhiteSpace(projectName) ? "UnknownProject" : projectName;
    }

    private FileSnapshotService EnsureServiceFor(string workingDir, string projectName)
    {
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            _service = null;
            _boundWorkingDir = null;
            _boundProjectName = null;
            return null;
        }

        if (_service == null ||
            !string.Equals(_boundWorkingDir, workingDir, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_boundProjectName, projectName, StringComparison.OrdinalIgnoreCase))
        {
            _boundWorkingDir = workingDir;
            _boundProjectName = projectName;
            _service = new FileSnapshotService(
                workingDir,
                Application.persistentDataPath,
                projectName);
        }

        return _service;
    }

    private string ResolveTargetFilePath(SvnTreeElement element, string workingDir)
    {
        if (element == null || string.IsNullOrWhiteSpace(element.FullPath))
            return string.Empty;

        string raw = element.FullPath.Trim();

        if (Path.IsPathRooted(raw))
            return Path.GetFullPath(raw);

        string relative = raw.Replace('\\', '/');
        while (relative.StartsWith("./", StringComparison.Ordinal))
            relative = relative.Substring(2);

        if (string.IsNullOrWhiteSpace(workingDir))
            return Path.GetFullPath(relative);

        string combined = Path.GetFullPath(Path.Combine(workingDir, relative));
        if (File.Exists(combined))
            return combined;

        string workName = Path.GetFileName(workingDir.TrimEnd('\\', '/'));
        if (!string.IsNullOrEmpty(workName) &&
            relative.StartsWith(workName + "/", StringComparison.OrdinalIgnoreCase))
        {
            string withoutPrefix = relative.Substring(workName.Length + 1);
            string alt = Path.GetFullPath(Path.Combine(workingDir, withoutPrefix));
            if (File.Exists(alt))
                return alt;
        }

        return combined;
    }

    private string ResolveRelativeTargetPath(
        string workingDir,
        string targetPath,
        SvnTreeElement element)
    {
        if (!string.IsNullOrWhiteSpace(workingDir) &&
            !string.IsNullOrWhiteSpace(targetPath) &&
            SVNShared.TryGetRelativePath(workingDir, targetPath, out string relativePath) &&
            !string.IsNullOrWhiteSpace(relativePath))
        {
            return relativePath.Replace('\\', '/').TrimStart('/');
        }

        string elementPath = element?.FullPath?.Trim();
        if (!string.IsNullOrWhiteSpace(elementPath) && !Path.IsPathRooted(elementPath))
        {
            string normalized = elementPath.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized.Substring(2);

            if (!normalized.StartsWith("../", StringComparison.Ordinal) &&
                normalized != "..")
            {
                return normalized;
            }
        }

        return null;
    }

    public void OpenForElement(SvnTreeElement element, Vector2? screenPos = null)
    {
        if (element == null || element.IsFolder)
            return;

        EnsureListeners();
        if (_operationCts == null)
            _operationCts = new CancellationTokenSource();

        SVNManager manager = SVNManager.Instance;
        string workingDir = manager?.WorkingDir;
        if (string.IsNullOrWhiteSpace(workingDir))
        {
            SVNLogBridge.LogWarning("[Snapshot] Cannot open snapshots: no project is loaded.");
            return;
        }

        string projectName = ResolveProjectName(manager, workingDir);
        EnsureServiceFor(workingDir, projectName);

        _currentElement = element;
        _currentWorkingDir = workingDir;
        _currentProjectName = projectName;
        ClearPendingConfirmation();

        gameObject.SetActive(true);

        if (titleText != null)
        {
            titleText.richText = false;
            titleText.text = "Snapshots: " + (element.Name ?? string.Empty);
        }

        if (descriptionInput != null)
            descriptionInput.text = string.Empty;

        CenterOnParent();
        RebuildList();
    }

    private void CenterOnParent()
    {
        if (!(transform is RectTransform rt))
            return;

        rt.anchorMin = new Vector2(0.5f, 0.5f);
        rt.anchorMax = new Vector2(0.5f, 0.5f);
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition = Vector2.zero;
        rt.localPosition = new Vector3(0f, 0f, rt.localPosition.z);
    }

    public void Hide()
    {
        CancelListLoad();
        ClearPendingConfirmation();
        gameObject.SetActive(false);
    }

    private PanelContext CaptureContext(bool requireRelativePath = false)
    {
        EnsureListeners();
        if (_operationCts == null)
            _operationCts = new CancellationTokenSource();

        if (_currentElement == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] Action aborted: no target file selected.");
            return null;
        }

        SVNManager manager = SVNManager.Instance;
        string workingDir = manager?.WorkingDir;

        if (string.IsNullOrWhiteSpace(workingDir) ||
            !string.Equals(workingDir, _currentWorkingDir, StringComparison.OrdinalIgnoreCase))
        {
            SVNLogBridge.LogWarning(
                "[Snapshot] Action aborted: project changed while the snapshot panel was open.");
            Hide();
            return null;
        }

        FileSnapshotService service = EnsureServiceFor(_currentWorkingDir, _currentProjectName);
        string targetPath = ResolveTargetFilePath(_currentElement, _currentWorkingDir);
        if (service == null || string.IsNullOrEmpty(targetPath))
        {
            SVNLogBridge.LogWarning("[Snapshot] Action aborted: snapshot service or target path is unavailable.");
            return null;
        }

        string relativePath = ResolveRelativeTargetPath(
            _currentWorkingDir,
            targetPath,
            _currentElement);

        if (requireRelativePath && string.IsNullOrWhiteSpace(relativePath))
        {
            SVNLogBridge.LogWarning(
                "[Snapshot] Action aborted: file is outside the working copy: " +
                EscapeTmp(targetPath));
            return null;
        }

        return new PanelContext
        {
            Manager = manager,
            WorkingDir = _currentWorkingDir,
            ProjectName = _currentProjectName,
            Service = service,
            Element = _currentElement,
            ElementName = _currentElement.Name ?? Path.GetFileName(targetPath),
            TargetPath = targetPath,
            RelativePath = relativePath
        };
    }

    private bool IsContextCurrent(PanelContext context)
    {
        return context != null &&
               this != null &&
               _currentElement == context.Element &&
               string.Equals(_currentWorkingDir, context.WorkingDir, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsProjectStillCurrent(PanelContext context)
    {
        string workingDir = SVNManager.Instance?.WorkingDir;
        return context != null &&
               !string.IsNullOrWhiteSpace(workingDir) &&
               string.Equals(workingDir, context.WorkingDir, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildList()
    {
        CancelListLoad();
        ClearPendingConfirmation();
        _localEntries.Clear();
        _revisionEntries.Clear();
        ClearRows();

        PanelContext context = CaptureContext();
        if (context == null || rowPrefab == null || listContainer == null)
            return;

        _listCts = new CancellationTokenSource();
        CancellationToken token = _listCts.Token;
        bool loadRevisions = includeSvnRevisionsToggle == null || includeSvnRevisionsToggle.isOn;

        _ = LoadListAsync(context, loadRevisions, token);
    }

    private async Task LoadListAsync(
        PanelContext context,
        bool loadRevisions,
        CancellationToken token)
    {
        try
        {
            List<FileSnapshotEntry> local = await context.Service
                .GetSnapshotsAsync(context.TargetPath, token)
                .ConfigureAwait(true);

            if (token.IsCancellationRequested || !IsContextCurrent(context) ||
                !gameObject.activeInHierarchy)
            {
                return;
            }

            _localEntries = local ?? new List<FileSnapshotEntry>();
            RenderRows();

            if (!loadRevisions)
                return;

            List<FileSnapshotEntry> revisions = await context.Service
                .GetSvnRevisionSnapshotsAsync(
                    context.WorkingDir,
                    context.TargetPath,
                    limit: 15,
                    token: token)
                .ConfigureAwait(true);

            if (token.IsCancellationRequested || !IsContextCurrent(context) ||
                !gameObject.activeInHierarchy)
            {
                return;
            }

            _revisionEntries = revisions ?? new List<FileSnapshotEntry>();
            RenderRows();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                SVNLogBridge.LogWarning(
                    "[Snapshot] Snapshot list unavailable: " + EscapeTmp(ex.Message));
            }
        }
    }

    private void ClearRows()
    {
        foreach (SnapshotRowController row in _spawnedRows)
        {
            if (row != null)
                Destroy(row.gameObject);
        }
        _spawnedRows.Clear();
    }

    private void RenderRows()
    {
        ClearRows();

        if (rowPrefab == null || listContainer == null)
            return;

        List<FileSnapshotEntry> entries = _localEntries
            .Concat(_revisionEntries)
            .Where(entry => entry != null)
            .OrderByDescending(entry => ParseEntryDate(entry.CreatedAtIso))
            .ThenByDescending(entry => entry.Source)
            .ToList();

        foreach (FileSnapshotEntry entry in entries)
        {
            SnapshotRowController row = Instantiate(rowPrefab, listContainer);
            row.Bind(
                entry,
                OnRestoreClicked,
                entry.Source == SnapshotSource.SvnRevision ? null : OnDeleteClicked,
                OnDiffClicked,
                canDiff: true);
            row.SetInteractable(!_isBusy);
            _spawnedRows.Add(row);
        }
    }

    private static DateTime ParseEntryDate(string value)
    {
        return DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out DateTime parsed)
            ? parsed
            : DateTime.MinValue;
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        bool interactable = !busy;

        SetButtonInteractable(saveSnapshotButton, interactable);
        SetButtonInteractable(openFolderButton, interactable);
        SetButtonInteractable(diffButton, interactable);
        SetButtonInteractable(blameButton, interactable);
        SetButtonInteractable(logButton, interactable);
        SetButtonInteractable(svnRevisionButton, interactable);
        SetButtonInteractable(propertiesButton, interactable);
        SetButtonInteractable(infoButton, interactable);
        SetButtonInteractable(diffHeadButton, interactable);
        SetButtonInteractable(updateFileButton, interactable);

        if (backupBeforeRestoreToggle != null)
            backupBeforeRestoreToggle.interactable = interactable;
        if (includeSvnRevisionsToggle != null)
            includeSvnRevisionsToggle.interactable = interactable;
        if (descriptionInput != null)
            descriptionInput.interactable = interactable;

        foreach (SnapshotRowController row in _spawnedRows)
        {
            if (row != null)
                row.SetInteractable(interactable);
        }
    }

    private static void SetButtonInteractable(Button button, bool interactable)
    {
        if (button != null)
            button.interactable = interactable;
    }

    private bool RequireConfirmation(
        string action,
        FileSnapshotEntry entry,
        PanelContext context)
    {
        string entryId = entry?.Id ?? string.Empty;

        if (string.Equals(_pendingAction, action, StringComparison.Ordinal) &&
            string.Equals(_pendingEntryId, entryId, StringComparison.Ordinal) &&
            string.Equals(_pendingTargetPath, context.TargetPath, StringComparison.OrdinalIgnoreCase))
        {
            ClearPendingConfirmation();
            return true;
        }

        _pendingAction = action;
        _pendingEntryId = entryId;
        _pendingTargetPath = context.TargetPath;

        string label = entry == null
            ? context.ElementName
            : (entry.Description ?? entry.Id ?? context.ElementName);

        SVNLogBridge.LogWarning(
            "[Snapshot] Click again to confirm " + action + ": " + EscapeTmp(label));
        return false;
    }

    private void ClearPendingConfirmation()
    {
        _pendingAction = null;
        _pendingEntryId = null;
        _pendingTargetPath = null;
    }

    private bool ValidateEntryForContext(FileSnapshotEntry entry, PanelContext context)
    {
        if (entry == null || context == null)
            return false;

        if (!string.IsNullOrWhiteSpace(entry.TargetFullPath) &&
            !string.Equals(
                Path.GetFullPath(entry.TargetFullPath),
                Path.GetFullPath(context.TargetPath),
                StringComparison.OrdinalIgnoreCase))
        {
            SVNLogBridge.LogWarning("[Snapshot] Action aborted: snapshot belongs to another file.");
            return false;
        }

        return true;
    }

    private void OnSaveSnapshotClicked()
    {
        if (_isBusy)
            return;

        PanelContext context = CaptureContext();
        if (context == null)
            return;

        if (!File.Exists(context.TargetPath))
        {
            SVNLogBridge.LogError(
                "Snapshot save failed: target file does not exist. raw='" +
                EscapeTmp(context.Element.FullPath) +
                "', resolved='" + EscapeTmp(context.TargetPath) +
                "', workingDir='" + EscapeTmp(context.WorkingDir) + "'");
            return;
        }

        string description = descriptionInput != null ? descriptionInput.text : string.Empty;
        _ = SaveSnapshotAsync(context, description);
    }

    private async Task SaveSnapshotAsync(PanelContext context, string description)
    {
        SetBusy(true);
        try
        {
            FileSnapshotEntry created = await context.Service
                .CreateSnapshotAsync(context.TargetPath, description, _operationCts.Token)
                .ConfigureAwait(true);

            SVNLogBridge.LogLine(
                "<color=" + SVNColors.Success + ">Snapshot saved:</color> " +
                EscapeTmp(created.StoredFileName));

            if (IsContextCurrent(context) && descriptionInput != null)
                descriptionInput.text = string.Empty;

            if (IsContextCurrent(context) && gameObject.activeInHierarchy)
                RebuildList();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError("Snapshot save failed: " + EscapeTmp(ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnDeleteClicked(FileSnapshotEntry entry)
    {
        if (_isBusy)
            return;

        PanelContext context = CaptureContext();
        if (context == null || !ValidateEntryForContext(entry, context))
            return;

        if (entry.Source == SnapshotSource.SvnRevision)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVN revisions cannot be deleted locally.");
            return;
        }

        if (!RequireConfirmation("delete", entry, context))
            return;

        _ = DeleteSnapshotAsync(context, entry);
    }

    private async Task DeleteSnapshotAsync(PanelContext context, FileSnapshotEntry entry)
    {
        SetBusy(true);
        try
        {
            FileSnapshotOperationResult result = await context.Service
                .DeleteSnapshotAsync(context.TargetPath, entry.Id, _operationCts.Token)
                .ConfigureAwait(true);

            if (result.Success)
            {
                SVNLogBridge.LogLine(
                    "<color=" + SVNColors.Warning + ">Snapshot deleted:</color> " +
                    EscapeTmp(entry.StoredFileName));

                if (IsContextCurrent(context) && gameObject.activeInHierarchy)
                    RebuildList();
            }
            else
            {
                SVNLogBridge.LogWarning(
                    "[Snapshot] Delete failed: " + EscapeTmp(result.ErrorMessage));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError("Snapshot delete failed: " + EscapeTmp(ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnRestoreClicked(FileSnapshotEntry entry)
    {
        if (_isBusy)
            return;

        PanelContext context = CaptureContext();
        if (context == null || !ValidateEntryForContext(entry, context))
            return;

        if (!RequireConfirmation("restore", entry, context))
            return;

        bool makeBackup = backupBeforeRestoreToggle == null || backupBeforeRestoreToggle.isOn;
        _ = RestoreSnapshotAsync(context, entry, makeBackup);
    }

    private async Task RestoreSnapshotAsync(
        PanelContext context,
        FileSnapshotEntry entry,
        bool makeBackup)
    {
        SetBusy(true);
        try
        {
            FileSnapshotOperationResult result;

            if (entry.Source == SnapshotSource.SvnRevision)
            {
                if (string.IsNullOrWhiteSpace(entry.Revision))
                {
                    SVNLogBridge.LogWarning("[Snapshot] Restore aborted: revision is missing.");
                    return;
                }

                string revisionFile = await context.Service
                    .MaterializeRevisionToTempAsync(
                        context.WorkingDir,
                        context.TargetPath,
                        entry.Revision,
                        _operationCts.Token)
                    .ConfigureAwait(true);

                if (!IsProjectStillCurrent(context))
                {
                    SVNLogBridge.LogWarning(
                        "[Snapshot] Restore aborted: project changed during revision export.");
                    return;
                }

                result = await context.Service
                    .RestoreSnapshotAsync(
                        revisionFile,
                        context.TargetPath,
                        makeBackup,
                        expectedSizeBytes: -1,
                        expectedSha256: null,
                        token: _operationCts.Token)
                    .ConfigureAwait(true);
            }
            else
            {
                result = await context.Service
                    .RestoreSnapshotAsync(
                        entry,
                        context.TargetPath,
                        makeBackup,
                        _operationCts.Token)
                    .ConfigureAwait(true);
            }

            if (!result.Success)
            {
                SVNLogBridge.LogError(
                    "Snapshot restore failed: " + EscapeTmp(result.ErrorMessage));
                return;
            }

            if (!string.IsNullOrEmpty(result.BackupFullPath))
            {
                SVNLogBridge.LogLine(
                    "<color=" + SVNColors.Dim + ">Pre-restore backup:</color> " +
                    EscapeTmp(result.BackupFullPath));
            }

            string sourceLabel = entry.Source == SnapshotSource.SvnRevision
                ? "SVN r" + entry.Revision
                : entry.CreatedAtIso;

            SVNLogBridge.LogLine(
                "<color=" + SVNColors.Header + ">Snapshot restored:</color> " +
                EscapeTmp(context.ElementName) + " (" + EscapeTmp(sourceLabel) + ")");

            SVNManager manager = SVNManager.Instance;
            if (manager != null && IsProjectStillCurrent(context))
            {
                manager.DiskChangesDetected = true;
                try
                {
                    await manager.RefreshStatus(force: true).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    SVNLogBridge.LogWarning(
                        "[Snapshot] File restored, but status refresh failed: " +
                        EscapeTmp(ex.Message));
                }
            }

            if (IsContextCurrent(context))
                Hide();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError("Snapshot restore failed: " + EscapeTmp(ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnDiffClicked(FileSnapshotEntry entry)
    {
        if (_isBusy)
            return;

        PanelContext context = CaptureContext();
        if (context == null || !ValidateEntryForContext(entry, context))
            return;

        SVNDiff diffModule = context.Manager?.GetModule<SVNDiff>();
        if (diffModule == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNDiff module is not available.");
            return;
        }

        _ = DiffEntryAsync(context, diffModule, entry);
    }

    private async Task DiffEntryAsync(
        PanelContext context,
        SVNDiff diffModule,
        FileSnapshotEntry entry)
    {
        SetBusy(true);
        try
        {
            string leftPath;
            string leftLabel;

            if (entry.Source == SnapshotSource.SvnRevision)
            {
                if (string.IsNullOrWhiteSpace(entry.Revision))
                {
                    SVNLogBridge.LogWarning("[Snapshot] Diff aborted: revision is missing.");
                    return;
                }

                leftPath = await context.Service
                    .MaterializeRevisionToTempAsync(
                        context.WorkingDir,
                        context.TargetPath,
                        entry.Revision,
                        _operationCts.Token)
                    .ConfigureAwait(true);
                leftLabel = "r" + entry.Revision + " (" + entry.CreatedAtIso + ")";
            }
            else
            {
                if (!context.Service.ResolveStoredSnapshotPath(
                        context.TargetPath,
                        entry,
                        out leftPath,
                        out string error))
                {
                    SVNLogBridge.LogError("[Snapshot] " + EscapeTmp(error));
                    return;
                }

                leftLabel = entry.CreatedAtIso;
            }

            if (!IsProjectStillCurrent(context))
            {
                SVNLogBridge.LogWarning("[Snapshot] Diff aborted: project changed.");
                return;
            }

            if (SVNUI.Instance?.DiffTargetFileInput != null)
                SVNUI.Instance.DiffTargetFileInput.text = context.TargetPath;

            diffModule.SetSnapshotDiffContext(context.TargetPath);
            ShowDiffWindowInApp(context.Manager);
            DiffPanel.GetOrFind()?.SyncSnapshotButtonState();
            Hide();

            await diffModule
                .ShowFileDiffAsync(leftPath, context.TargetPath, leftLabel, openExternal: true)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError("[Snapshot] Diff failed: " + EscapeTmp(ex.Message));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnOpenSnapshotFolderClicked()
    {
        PanelContext context = _currentElement != null ? CaptureContext() : null;
        string dir;

        if (context != null)
        {
            dir = context.Service.GetFileSnapshotDirectory(context.TargetPath);
        }
        else
        {
            EnsureInitialized();
            dir = _service?.RootDirectory ?? Application.persistentDataPath;
        }

        if (string.IsNullOrWhiteSpace(dir))
        {
            SVNLogBridge.LogWarning("[Snapshot] Cannot open folder: snapshot directory is empty.");
            return;
        }

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo
            {
                FileName = Path.GetFullPath(dir),
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Failed to open folder '" + EscapeTmp(dir) + "': " +
                EscapeTmp(ex.Message));
        }
    }

    private void OpenRevisionPanelForCurrentFile()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        Hide();

        SVNRevision revisionModule = context.Manager?.GetModule<SVNRevision>();
        if (revisionModule != null)
        {
            revisionModule.OpenRevisionForPath(
                context.RelativePath,
                revision: string.Empty,
                focusRevisionInput: true);
            return;
        }

        RevisionPanel revisionPanel =
            FindFirstObjectByType<RevisionPanel>(FindObjectsInactive.Include);
        if (revisionPanel != null)
        {
            ActivateHierarchy(revisionPanel.transform);
            revisionPanel.transform.SetAsLastSibling();
            revisionPanel.ShowForPath(
                context.RelativePath,
                revision: string.Empty,
                focusRevisionInput: true);
        }
        else
        {
            SVNLogBridge.LogWarning("[Snapshot] RevisionPanel not found in scene.");
        }
    }

    private void OnRestoreFromRevisionClicked() => OpenRevisionPanelForCurrentFile();

    private void OnPropertiesClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNProperties module = context.Manager?.GetModule<SVNProperties>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNProperties module is not available.");
            return;
        }

        Hide();
        _ = LoadPropertiesSafelyAsync(module, context.RelativePath);
    }

    private static async Task LoadPropertiesSafelyAsync(
        SVNProperties module,
        string relativePath)
    {
        try
        {
            await module.ShowPropertiesInConsoleAsync(relativePath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Properties failed for '" + EscapeTmp(relativePath) + "': " +
                EscapeTmp(ex.Message));
        }
    }

    private void OnInfoClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNInfo module = context.Manager?.GetModule<SVNInfo>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNInfo module is not available.");
            return;
        }

        Hide();
        _ = LoadInfoSafelyAsync(module, context.RelativePath);
    }

    private static async Task LoadInfoSafelyAsync(SVNInfo module, string relativePath)
    {
        try
        {
            await module.ShowInfoInConsoleAsync(relativePath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Info failed for '" + EscapeTmp(relativePath) + "': " +
                EscapeTmp(ex.Message));
        }
    }

    private void OnLogWorkingFileClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNLog module = context.Manager?.GetModule<SVNLog>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNLog module is not available.");
            return;
        }

        Hide();
        module.OpenLogForPath(context.RelativePath);
    }

    private void OnBlameWorkingFileClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNBlame module = context.Manager?.GetModule<SVNBlame>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNBlame module is not available.");
            return;
        }

        if (SVNUI.Instance?.BlameTargetFileInput != null)
            SVNUI.Instance.BlameTargetFileInput.text = context.RelativePath;

        SvnTreeElement elementForPanel = context.Element ?? new SvnTreeElement
        {
            FullPath = context.RelativePath,
            Name = Path.GetFileName(context.TargetPath),
            IsFolder = false
        };

        Hide();

        BlamePanel blamePanel =
            FindFirstObjectByType<BlamePanel>(FindObjectsInactive.Include);
        if (blamePanel != null)
        {
            ActivateHierarchy(blamePanel.transform);
            blamePanel.transform.SetAsLastSibling();
            blamePanel.OpenForSnapshotElement(elementForPanel, runImmediately: false);
        }
        else
        {
            ShowBlameWindowInApp(context.Manager);
        }

        _ = ShowBlameSafelyAsync(module, context.RelativePath);
    }

    private static async Task ShowBlameSafelyAsync(SVNBlame module, string relativePath)
    {
        try
        {
            await module.ShowBlame(relativePath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Blame failed for '" + EscapeTmp(relativePath) + "': " +
                EscapeTmp(ex.Message));
        }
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
        BlamePanel blamePanel =
            FindFirstObjectByType<BlamePanel>(FindObjectsInactive.Include);
        if (blamePanel != null)
        {
            blamePanel.gameObject.SetActive(true);
            blamePanel.transform.SetAsLastSibling();
        }

        InvokePanelHandlerMethod(manager, "Button_OpenBlame");
    }

    private void OnDiffWorkingFileClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNDiff module = context.Manager?.GetModule<SVNDiff>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNDiff module is not available.");
            return;
        }

        if (SVNUI.Instance?.DiffTargetFileInput != null)
            SVNUI.Instance.DiffTargetFileInput.text = context.RelativePath;

        module.SetDiffTargetPath(context.RelativePath);
        ShowDiffWindowInApp(context.Manager);
        DiffPanel.GetOrFind()?.SyncSnapshotButtonState();
        Hide();

        _ = ShowDiffSafelyAsync(module, context.RelativePath);
    }

    private static async Task ShowDiffSafelyAsync(SVNDiff module, string relativePath)
    {
        try
        {
            await module.ShowDiff(relativePath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Diff failed for '" + EscapeTmp(relativePath) + "': " +
                EscapeTmp(ex.Message));
        }
    }

    private void OnDiffHeadClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNDiff module = context.Manager?.GetModule<SVNDiff>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNDiff module is not available.");
            return;
        }

        if (SVNUI.Instance?.DiffTargetFileInput != null)
            SVNUI.Instance.DiffTargetFileInput.text = context.RelativePath;

        module.SetDiffTargetPath(context.RelativePath);
        ShowDiffWindowInApp(context.Manager);
        DiffPanel.GetOrFind()?.SyncSnapshotButtonState();
        Hide();

        TextMeshProUGUI diffConsole = SVNUI.Instance?.DiffConsoleText;
        if (diffConsole != null)
        {
            diffConsole.richText = true;
            diffConsole.text =
                "<color=#00D0FF>Loading SVN diff vs HEAD...</color> " +
                EscapeTmp(context.RelativePath);
        }

        _ = LoadDiffHeadSafelyAsync(module, context.RelativePath);
    }

    private static async Task LoadDiffHeadSafelyAsync(
        SVNDiff module,
        string relativePath)
    {
        try
        {
            await module.ShowDiffAgainstHeadAsync(relativePath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Diff vs HEAD failed for '" + EscapeTmp(relativePath) + "': " +
                EscapeTmp(ex.Message));
        }
    }

    private void OnUpdateFileClicked()
    {
        PanelContext context = CaptureContext(requireRelativePath: true);
        if (context == null)
            return;

        SVNUpdate module = context.Manager?.GetModule<SVNUpdate>();
        if (module == null)
        {
            SVNLogBridge.LogWarning("[Snapshot] SVNUpdate module is not available.");
            return;
        }

        Hide();
        _ = UpdateFileSafelyAsync(module, context.RelativePath);
    }

    private static async Task UpdateFileSafelyAsync(
        SVNUpdate module,
        string relativePath)
    {
        try
        {
            await module.UpdateSingleFileAsync(relativePath).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogError(
                "[Snapshot] Update file failed for '" + EscapeTmp(relativePath) + "': " +
                EscapeTmp(ex.Message));
        }
    }

    private static void ShowDiffWindowInApp(SVNManager manager)
    {
        DiffPanel diffPanel = DiffPanel.GetOrFind();
        if (diffPanel != null)
        {
            diffPanel.gameObject.SetActive(true);
            diffPanel.transform.SetAsLastSibling();
        }

        TextMeshProUGUI diffConsole = SVNUI.Instance?.DiffConsoleText;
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

        InvokePanelHandlerMethod(manager, "ShowDiffPanel");
    }

    private static void InvokePanelHandlerMethod(SVNManager manager, string methodName)
    {
        if (manager?.PanelHandler == null)
            return;

        try
        {
            object panelHandler = manager.PanelHandler;
            System.Reflection.MethodInfo method = panelHandler.GetType().GetMethod(
                methodName,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);
            method?.Invoke(panelHandler, null);
        }
        catch (Exception ex)
        {
            SVNLogBridge.LogWarning(
                "[Snapshot] Panel handler method '" + methodName + "' failed: " +
                EscapeTmp(ex.Message));
        }
    }

    private static string EscapeTmp(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        return text.IndexOf('<') < 0
            ? text
            : text.Replace("<", "<noparse><</noparse>");
    }
}
