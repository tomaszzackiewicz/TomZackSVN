using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SFB;
using SVN.Core;
using UnityEngine;

[DisallowMultipleComponent]
public class RevisionPanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;
    private bool _isDestroyed;
    private int _sessionVersion;

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        Interlocked.Increment(ref _sessionVersion);
        EnsureBound();
    }

    private void OnDisable()
    {
        Interlocked.Increment(ref _sessionVersion);
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        svnUI = null;
        svnManager = null;
    }

    private bool EnsureBound()
    {
        if (svnUI == null)
            svnUI = SVNUI.Instance;

        if (svnManager == null)
            svnManager = SVNManager.Instance;

        return svnManager != null;
    }

    private bool CanHandleAction()
    {
        return !_isDestroyed && isActiveAndEnabled && !SVNLogBridge.IsShuttingDown;
    }

    private SVNRevision GetModule()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return null;

        EnsureBound();
        SVNRevision module = svnManager?.GetModule<SVNRevision>();
        if (module == null)
            LogErrorSafe("[RevisionPanel] SVNRevision module is not available.");
        return module;
    }

    public void Button_BrowsePath()
    {
        if (!CanHandleAction()) return;
        SVNRevision module = GetModule();
        if (module == null) return;

        try { module.BrowsePath(); }
        catch (Exception ex) { LogExceptionSafe(ex); }
    }

    public void Button_UpdateToRevision() => InvokeModule(m => m.UpdateToRevisionButton(), nameof(SVNRevision.UpdateToRevisionButton));
    public void Button_ExportRevision() => InvokeModule(m => m.ExportRevisionButton(), nameof(SVNRevision.ExportRevisionButton));
    public void Button_RevertRevision() => InvokeModule(m => m.RevertCommitsButton(), nameof(SVNRevision.RevertCommitsButton));

    public void Button_RestoreSingleFileFromRevision() => RunAsync(RestoreSingleFileFromRevisionAsync, nameof(RestoreSingleFileFromRevisionAsync));
    public void Button_ExtractSingleFileFromRevision() => RunAsync(ExtractSingleFileFromRevisionAsync, nameof(ExtractSingleFileFromRevisionAsync));
    public void Button_ExtractFolderFromRevision() => RunAsync(ExtractFolderFromRevisionAsync, nameof(ExtractFolderFromRevisionAsync));
    public void Button_RevertForPath() => RunAsync(RevertPathFromInputAsync, nameof(RevertPathFromInputAsync));
    public void Button_DiffRevisionRange() => RunAsync(() => DiffRevisionRangeFromInputAsync(openExternal: false), nameof(DiffRevisionRangeFromInputAsync));
    public void Button_DiffRevisionRangeExternal() => RunAsync(() => DiffRevisionRangeFromInputAsync(openExternal: true), "DiffRevisionRangeExternal");

    private void InvokeModule(Action<SVNRevision> action, string operationName)
    {
        if (!CanHandleAction() || action == null)
            return;

        SVNRevision module = GetModule();
        if (module == null)
            return;

        try { action(module); }
        catch (Exception ex)
        {
            LogErrorSafe($"[RevisionPanel] {operationName} failed: {ex.Message}");
            LogExceptionSafe(ex);
        }
    }

    public void Button_BackToSnapshots()
    {
        if (!CanHandleAction())
            return;

        EnsureBound();

        try { svnManager?.PanelHandler?.Button_OpenSnapshot(); }
        catch (Exception ex) { LogExceptionSafe(ex); }

        try
        {
            FileSnapshotPanel snapshotPanel = FileSnapshotPanel.GetOrFind();
            if (snapshotPanel != null)
            {
                if (!snapshotPanel.gameObject.activeSelf)
                    snapshotPanel.gameObject.SetActive(true);

                snapshotPanel.EnsureInitialized();
            }
        }
        catch (Exception ex)
        {
            LogExceptionSafe(ex);
        }
    }

    private async Task RevertPathFromInputAsync()
    {
        int version = _sessionVersion;
        if (!CanHandleAction() || !EnsureBound())
            return;

        if (svnUI == null)
        {
            LogErrorSafe("[RevisionPanel] SVNUI.Instance is not ready yet.");
            return;
        }
        if (svnUI.RevisionFilePathInput == null)
        {
            LogErrorSafe("[RevisionPanel] RevisionFilePathInput is not assigned in SVNUI.");
            return;
        }

        string path = svnUI.RevisionFilePathInput.text?.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Revert Path] Please enter a file or folder path.</color>");
            return;
        }

        SVNRevision module = GetModule();
        if (module == null)
            return;

        await module.RevertPathAsync(path).ConfigureAwait(false);

        if (!IsSessionActive(version))
            return;
    }

    private async Task RestoreSingleFileFromRevisionAsync()
    {
        int version = _sessionVersion;
        if (!CanHandleAction() || !EnsureBound())
            return;

        if (svnUI == null)
        {
            LogErrorSafe("[RevisionPanel] SVNUI.Instance is not ready yet.");
            return;
        }

        string rev = svnUI.UpdateRevisionInput?.text?.Trim()?.TrimStart('r', 'R');
        string filePath = svnUI.RevisionFilePathInput?.text?.Trim();

        if (string.IsNullOrWhiteSpace(rev))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Restore File] Please enter a revision number.</color>");
            return;
        }
        if (!long.TryParse(rev, out _))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Restore File] Invalid revision format (numbers only, e.g. 150).</color>");
            return;
        }
        if (string.IsNullOrWhiteSpace(filePath))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Restore File] Please enter a file path.</color>");
            return;
        }

        SVNRevision module = GetModule();
        if (module == null)
            return;

        await module.RestoreSingleFileAsync(filePath, rev).ConfigureAwait(false);

        if (!IsSessionActive(version))
            return;
    }

    private async Task ExtractSingleFileFromRevisionAsync()
    {
        int version = _sessionVersion;
        if (!CanHandleAction() || !EnsureBound())
            return;

        if (svnUI == null)
        {
            LogErrorSafe("[RevisionPanel] SVNUI.Instance is not ready yet.");
            return;
        }

        string rev = svnUI.UpdateRevisionInput?.text?.Trim()?.TrimStart('r', 'R');
        string filePath = svnUI.RevisionFilePathInput?.text?.Trim();

        if (string.IsNullOrWhiteSpace(rev) || string.IsNullOrWhiteSpace(filePath))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Extract File] Revision and file path are required.</color>");
            return;
        }

        if (!long.TryParse(rev, out _))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Extract File] Invalid revision format (numbers only, e.g. 150).</color>");
            return;
        }

        SVNRevision module = GetModule();
        if (module == null)
            return;

        string originalName = Path.GetFileName(filePath);
        string extension = Path.GetExtension(originalName).TrimStart('.');
        string suggestedName = $"{Path.GetFileNameWithoutExtension(originalName)}_r{rev}";
        string startingDirectory = svnManager?.WorkingDir ?? string.Empty;

        string chosenPath = StandaloneFileBrowser.SaveFilePanel(
            "Extract File From SVN Revision",
            startingDirectory,
            suggestedName,
            extension
        );

        if (!IsSessionActive(version))
            return;

        if (string.IsNullOrEmpty(chosenPath))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Extract File] Destination selection cancelled.</color>");
            return;
        }

        await module.ExtractSingleFileToAsync(filePath, rev, chosenPath).ConfigureAwait(false);
    }

    private async Task ExtractFolderFromRevisionAsync()
    {
        int version = _sessionVersion;
        if (!CanHandleAction() || !EnsureBound())
            return;

        if (svnUI == null)
        {
            LogErrorSafe("[RevisionPanel] SVNUI.Instance is not ready yet.");
            return;
        }

        string rev = svnUI.UpdateRevisionInput?.text?.Trim()?.TrimStart('r', 'R');
        string folderPath = svnUI.RevisionFilePathInput?.text?.Trim();

        if (string.IsNullOrWhiteSpace(folderPath))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Extract Folder] Please enter or Browse a folder path first.</color>");
            return;
        }

        if (string.IsNullOrWhiteSpace(rev))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Extract Folder] No revision entered - using HEAD (latest server state).</color>");
            rev = "HEAD";
        }
        else if (!rev.Equals("HEAD", StringComparison.OrdinalIgnoreCase) && !long.TryParse(rev, out _))
        {
            LogLineSafe($"<color={SVNColors.Warning}>[Extract Folder] Invalid revision format (numbers only, e.g. 150, or HEAD).</color>");
            return;
        }

        SVNRevision module = GetModule();
        if (module == null)
            return;

        string workingDir = svnManager?.WorkingDir ?? string.Empty;

        try
        {
            string rawFolder = folderPath.TrimEnd('/', '\\');
            string folderName;
            if (rawFolder == "." || rawFolder.Length == 0)
            {
                folderName = string.IsNullOrWhiteSpace(workingDir)
                    ? "WorkingCopy"
                    : new DirectoryInfo(workingDir).Name;
            }
            else
            {
                folderName = Path.GetFileName(rawFolder);
            }

            string suggestedName = $"{folderName}_{rev}";

            string[] selectedFolders = StandaloneFileBrowser.OpenFolderPanel(
                "Select Destination Folder for SVN Export",
                workingDir,
                false
            );

            if (!IsSessionActive(version))
                return;

            if (selectedFolders == null || selectedFolders.Length == 0 || string.IsNullOrEmpty(selectedFolders[0]))
            {
                LogLineSafe($"<color={SVNColors.Warning}>[Extract Folder] Destination selection cancelled.</color>");
                return;
            }

            string chosenParentFolder = selectedFolders[0];
            string targetPath = Path.Combine(chosenParentFolder, suggestedName);
            int counter = 1;
            while (Directory.Exists(targetPath))
            {
                targetPath = Path.Combine(chosenParentFolder, $"{suggestedName}_{counter}");
                counter++;
            }

            await module.ExtractFolderToAsync(folderPath, rev, targetPath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                LogLineSafe($"<color={SVNColors.Warning}>[RevisionPanel] Failed to extract folder: {ex.Message}</color>");
        }
    }

    public void ShowForPath(string relativePath, string revision = null, bool focusRevisionInput = true)
    {
        if (!CanHandleAction())
            return;

        EnsureBound();

        if (!gameObject.activeSelf)
            gameObject.SetActive(true);

        try { svnManager?.PanelHandler?.Button_OpenRevision(); }
        catch (Exception ex) { LogExceptionSafe(ex); }

        SVNRevision module = GetModule();
        if (module != null)
        {
            try
            {
                module.SetRevisionTargetPath(relativePath, revision, focusRevisionInput);
                return;
            }
            catch (Exception ex)
            {
                LogExceptionSafe(ex);
            }
        }

        if (svnUI?.RevisionFilePathInput != null && !string.IsNullOrWhiteSpace(relativePath))
        {
            svnUI.RevisionFilePathInput.text = relativePath;
            svnUI.RevisionFilePathInput.ForceLabelUpdate();
        }

        if (revision != null && svnUI?.UpdateRevisionInput != null)
        {
            svnUI.UpdateRevisionInput.text = revision;
            svnUI.UpdateRevisionInput.ForceLabelUpdate();
        }

        if (focusRevisionInput && svnUI?.UpdateRevisionInput != null)
            svnUI.UpdateRevisionInput.ActivateInputField();
    }

    private async Task DiffRevisionRangeFromInputAsync(bool openExternal = false)
    {
        int version = _sessionVersion;
        if (!CanHandleAction() || !EnsureBound())
            return;

        if (svnUI == null)
        {
            LogErrorSafe("[RevisionPanel] SVNUI.Instance is not ready yet.");
            return;
        }

        string filePath = svnUI.RevisionFilePathInput?.text?.Trim();
        string revInput = svnUI.UpdateRevisionInput?.text?.Trim();

        SVNRevision module = GetModule();
        if (module == null)
            return;

        await module.DiffRevisionRangeAsync(filePath, revInput, openExternal).ConfigureAwait(false);

        if (!IsSessionActive(version))
            return;
    }

    private async void RunAsync(Func<Task> operation, string operationName)
    {
        if (operation == null || !CanHandleAction())
            return;

        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Anulowanie jest oczekiwane.
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
            {
                LogErrorSafe($"[RevisionPanel] {operationName} failed: {ex.Message}");
                LogExceptionSafe(ex);
            }
        }
    }

    private bool IsSessionActive(int version)
    {
        return !_isDestroyed &&
               !SVNLogBridge.IsShuttingDown &&
               this != null &&
               gameObject.activeInHierarchy &&
               version == _sessionVersion;
    }

    private static void LogLineSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogLine(message); }
        catch { }
    }

    private static void LogErrorSafe(string message)
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.LogError(message); }
        catch
        {
            try { Debug.LogError(message); }
            catch { }
        }
    }

    private static void LogExceptionSafe(Exception ex)
    {
        if (SVNLogBridge.IsShuttingDown || ex == null)
            return;

        try { SVNLogBridge.LogException(ex); }
        catch
        {
            try { Debug.LogException(ex); }
            catch { }
        }
    }
}
