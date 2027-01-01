using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.Events;

public class ProjectSelectionPanel : MonoBehaviour
{
    [Header("UI References")]
    [SerializeField] private GameObject projectButtonPrefab;
    [SerializeField] private Transform container;

    [Header("Add Project UI Container")]
    [SerializeField] private GameObject addProjectSubPanel;

    [Header("Relocate Panel")]
    [SerializeField] private GameObject relocateProjectSubPanel;
    [SerializeField] private TMP_InputField relocateNewUrlInput;

    [Header("Rename Panel")]
    [SerializeField] private GameObject renameProjectSubPanel;
    [SerializeField] private TMP_InputField renameNewNameInput;
    [Tooltip("Opcjonalna etykieta pokazująca sugerowaną auto-nazwę (UrlName (folder)).")]
    [SerializeField] private TMP_Text renameAutoNameHintLabel = null;

    [Header("Search & Sort")]
    [SerializeField] private TMP_InputField searchInput;
    [SerializeField] private TMP_Dropdown sortDropdown;

    private SVNUI svnUI;
    private SVNManager svnManager;
    private List<SVNProject> projects = new List<SVNProject>();
    private SVNProject _projectToRelocate;
    private SVNProject _projectToRename;

    private int _isRelocating;
    private int _isRenaming;
    private int _sessionVersion;

    private List<SVNProject> _allProjects = new List<SVNProject>();
    private volatile bool _dataDirty = true;
    private bool _isDestroyed;
    private bool _eventsSubscribed;
    private bool _addPanelListenersAttached;

    private string _renderFingerprint;
    private int _reloadInFlight;

    // Przelaczanie projektu: jedno naraz, latest-wins.
    private readonly object _switchGate = new object();
    private bool _switching;
    private SVNProject _pendingProject;

    private UnityAction<string> _onSearchChanged;
    private UnityAction<int> _onSortChanged;

    private void Awake()
    {
        _isDestroyed = false;
        EnsureBound();
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();

        if (sortDropdown != null && sortDropdown.options.Count == 0)
        {
            sortDropdown.ClearOptions();
            sortDropdown.AddOptions(new List<string> { "Name", "Last Opened" });
            sortDropdown.value = 0;
        }

        _onSearchChanged = _ => RenderList();
        _onSortChanged = _ => RenderList();

        SubscribePanelEvents();

        if (_dataDirty)
            RefreshList();
        else
            RenderList();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
        Interlocked.Increment(ref _sessionVersion);

        if (SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        SubscribePanelEvents();

        if (_dataDirty)
            RefreshList();
        else
            RenderList();
    }

    private void OnDisable()
    {
        Interlocked.Increment(ref _sessionVersion);
        DetachAddProjectListeners();
        UnsubscribePanelEvents();
    }

    private void OnProjectLoaded(SVNProject project)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        int version = _sessionVersion;
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown || version != _sessionVersion)
                return;

            RefreshList();
        });
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        Interlocked.Increment(ref _sessionVersion);
        DetachAddProjectListeners();
        UnsubscribePanelEvents();

        _projectToRelocate = null;
        _projectToRename = null;
        svnUI = null;
        svnManager = null;
    }

    private bool EnsureBound()
    {
        if (svnManager == null)
            svnManager = SVNManager.Instance;

        if (svnUI == null)
            svnUI = SVNUI.Instance;

        return svnManager != null;
    }

    private void SubscribePanelEvents()
    {
        if (_eventsSubscribed)
            return;

        if (searchInput != null && _onSearchChanged != null)
            searchInput.onValueChanged.AddListener(_onSearchChanged);

        if (sortDropdown != null && _onSortChanged != null)
            sortDropdown.onValueChanged.AddListener(_onSortChanged);

        if (svnManager != null)
            svnManager.OnProjectChanged += OnProjectLoaded;

        _eventsSubscribed = true;
    }

    private void UnsubscribePanelEvents()
    {
        if (!_eventsSubscribed)
            return;

        if (searchInput != null && _onSearchChanged != null)
        {
            try { searchInput.onValueChanged.RemoveListener(_onSearchChanged); }
            catch { }
        }

        if (sortDropdown != null && _onSortChanged != null)
        {
            try { sortDropdown.onValueChanged.RemoveListener(_onSortChanged); }
            catch { }
        }

        if (svnManager != null)
        {
            try { svnManager.OnProjectChanged -= OnProjectLoaded; }
            catch { }
        }

        _eventsSubscribed = false;
    }

    private void AttachAddProjectListeners(SVNUI ui)
    {
        DetachAddProjectListeners();
        if (ui == null)
            return;

        if (ui.AddProjectRepoUrlInput != null)
            ui.AddProjectRepoUrlInput.onEndEdit.AddListener(OnUrlInputEndEdit);

        if (ui.AddProjectKeyPathInput != null)
            ui.AddProjectKeyPathInput.onEndEdit.AddListener(OnAddProjectKeyEndEdit);

        if (ui.AddProjectFolderPathInput != null)
            ui.AddProjectFolderPathInput.onEndEdit.AddListener(OnAddProjectFolderEndEdit);

        _addPanelListenersAttached = true;
    }

    private void DetachAddProjectListeners()
    {
        if (!_addPanelListenersAttached)
            return;

        SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
        if (ui != null)
        {
            if (ui.AddProjectRepoUrlInput != null)
            {
                try { ui.AddProjectRepoUrlInput.onEndEdit.RemoveListener(OnUrlInputEndEdit); }
                catch { }
            }

            if (ui.AddProjectKeyPathInput != null)
            {
                try { ui.AddProjectKeyPathInput.onEndEdit.RemoveListener(OnAddProjectKeyEndEdit); }
                catch { }
            }

            if (ui.AddProjectFolderPathInput != null)
            {
                try { ui.AddProjectFolderPathInput.onEndEdit.RemoveListener(OnAddProjectFolderEndEdit); }
                catch { }
            }
        }

        _addPanelListenersAttached = false;
    }

    private static string NormalizePath(string path)
        => (path ?? string.Empty).Replace('\\', '/').TrimEnd('/');

    // Wywolywane tylko w tle z RefreshList. Bez Unity API.
    private void ReloadDataCore()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        List<SVNProject> allProjects = ProjectSettings.LoadProjects() ?? new List<SVNProject>();

        bool needsMigrationSave = false;
        int i = 0;
        foreach (SVNProject p in allProjects)
        {
            if (p == null) continue;
            if (p.lastOpened == default(DateTime) || p.lastOpened.Year < 2000)
            {
                p.lastOpened = DateTime.UtcNow.AddSeconds(-i);
                needsMigrationSave = true;
            }
            i++;
        }

        if (needsMigrationSave)
        {
            try { ProjectSettings.SaveProjects(allProjects); }
            catch { }
        }

        _allProjects = allProjects;
        _dataDirty = false;
    }

    private void RenderList()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (container == null || !isActiveAndEnabled)
            return;

        bool sortByDate = sortDropdown != null && sortDropdown.value == 1;

        IEnumerable<SVNProject> source = _allProjects.Where(p => p != null);
        source = sortByDate
            ? source.OrderByDescending(p => p.lastOpened)
            : source.OrderBy(p => p.projectName ?? string.Empty, StringComparer.OrdinalIgnoreCase);

        string filter = searchInput?.text?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(filter))
            source = source.Where(p => (p.projectName ?? string.Empty).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

        projects = source.ToList();

        string fingerprint = string.Join("|",
            projects.Select(p => $"{p.projectName}|{NormalizePath(p.workingDir)}|{p.lastOpened.Ticks}"));

        if (string.Equals(fingerprint, _renderFingerprint, StringComparison.Ordinal) && container.childCount > 0)
            return;

        _renderFingerprint = fingerprint;

        var toDestroy = new List<GameObject>(container.childCount);
        foreach (Transform child in container)
        {
            if (child != null)
                toDestroy.Add(child.gameObject);
        }

        foreach (GameObject go in toDestroy)
            Destroy(go);

        if (projectButtonPrefab == null)
            return;

        foreach (SVNProject project in projects)
        {
            GameObject itemObj = Instantiate(projectButtonPrefab, container);
            ProjectUIItem uiItem = itemObj.GetComponent<ProjectUIItem>();
            if (uiItem == null)
                continue;

            SVNProject captured = project;

            if (uiItem.projectNameText != null)
                uiItem.projectNameText.text = captured.projectName ?? string.Empty;

            if (uiItem.dateText != null)
                uiItem.dateText.text = captured.lastOpened.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

            if (uiItem.selectButton != null)
            {
                uiItem.selectButton.onClick.RemoveAllListeners();
                uiItem.selectButton.onClick.AddListener(() => OnProjectSelected(captured));
            }

            if (uiItem.deleteButton != null)
            {
                uiItem.deleteButton.onClick.RemoveAllListeners();
                uiItem.deleteButton.onClick.AddListener(() => Button_DeleteProject(captured));
            }

            if (uiItem.relocateButton != null)
            {
                uiItem.relocateButton.onClick.RemoveAllListeners();
                uiItem.relocateButton.onClick.AddListener(() => Button_OpenRelocatePanel(captured));
            }

            if (uiItem.renameButton != null)
            {
                uiItem.renameButton.onClick.RemoveAllListeners();
                uiItem.renameButton.onClick.AddListener(() => Button_OpenRenamePanel(captured));
            }
        }
    }

    public void RefreshList()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        _dataDirty = true;

        // FIX: LoadProjects (IO + parsowanie) szlo synchronicznie na
        // main threadzie przy kazdym RefreshList, m.in. z
        // OnProjectChanged po przelaczeniu projektu. Teraz laduje
        // w tle, render wraca dispatcherem. Kolejne wywolania w
        // trakcie ladowania tylko ustawiaja _dataDirty.
        if (Interlocked.CompareExchange(ref _reloadInFlight, 1, 0) == 1)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                ReloadDataCore();
            }
            catch
            {
                // Lista zostaje poprzednia, render nizej i tak pojdzie.
            }
            finally
            {
                Interlocked.Exchange(ref _reloadInFlight, 0);
            }

            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                    return;

                RenderList();

                if (_dataDirty)
                    RefreshList();
            });
        });
    }

    #region Rename

    public void Button_OpenRenamePanel(SVNProject project)
    {
        if (project == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        _projectToRename = project;

        if (renameNewNameInput != null)
            renameNewNameInput.text = project.projectName ?? string.Empty;

        UpdateRenameAutoHint(project);

        if (renameProjectSubPanel != null && !renameProjectSubPanel.activeSelf)
            renameProjectSubPanel.SetActive(true);
    }

    public void Button_ResetRenameToAuto()
    {
        if (_projectToRename == null || renameNewNameInput == null)
            return;

        string auto = SVNProjectNaming.BuildDisplayName(
            _projectToRename.repoUrl,
            _projectToRename.workingDir);

        if (string.IsNullOrWhiteSpace(auto))
            auto = _projectToRename.projectName ?? string.Empty;

        renameNewNameInput.text = auto;
    }

    public void Button_ConfirmRename()
    {
        if (_projectToRename == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (Interlocked.CompareExchange(ref _isRenaming, 1, 0) == 1)
        {
            SVNLogBridge.LogLine($"<color={SVNColors.StatusDeleted}>>Rename already in progress...</color>");
            return;
        }

        string newName = renameNewNameInput?.text?.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            SVNLogBridge.LogError("Project name cannot be empty.");
            Interlocked.Exchange(ref _isRenaming, 0);
            return;
        }

        SVNProject projectToRename = _projectToRename;

        try
        {
            string targetDir = NormalizePath(projectToRename.workingDir);
            bool duplicate = _allProjects.Any(p =>
                p != null &&
                !string.Equals(NormalizePath(p.workingDir), targetDir, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(p.projectName, newName, StringComparison.OrdinalIgnoreCase));

            if (duplicate)
            {
                string auto = SVNProjectNaming.BuildDisplayName(
                    projectToRename.repoUrl, projectToRename.workingDir);

                SVNLogBridge.LogLine(
                    $"<color={SVNColors.Warning}>[Rename]</color> Inny projekt ma już nazwę '{newName}'. " +
                    $"Rozważ wyróżnik (np. „{auto}”), żeby łatwiej je rozróżnić w tabeli.");
            }
        }
        catch { }

        _ = ExecuteRenameAsync(projectToRename, newName).ContinueWith(t =>
        {
            Interlocked.Exchange(ref _isRenaming, 0);
            if (t.IsFaulted && t.Exception?.InnerException is not OperationCanceledException)
            {
                string msg = t.Exception.InnerException?.Message ?? "Unknown error";
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogError($"[Rename] Failed: {msg}");
                });
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        Button_CancelRename();
    }

    public void Button_CancelRename()
    {
        _projectToRename = null;
        if (renameProjectSubPanel != null && renameProjectSubPanel.activeSelf)
            renameProjectSubPanel.SetActive(false);
    }

    private void UpdateRenameAutoHint(SVNProject project)
    {
        if (renameAutoNameHintLabel == null)
            return;

        string auto = SVNProjectNaming.BuildDisplayName(project?.repoUrl, project?.workingDir);
        renameAutoNameHintLabel.text = string.IsNullOrWhiteSpace(auto) ? string.Empty : $"Auto: {auto}";
    }

    private async Task ExecuteRenameAsync(SVNProject project, string newName)
    {
        try
        {
            await Task.Run(() =>
            {
                if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                    return;

                bool updated = ProjectSettings.UpdateProject(project.workingDir, p => p.projectName = newName);

                if (updated)
                {
                    SVNLogBridge.LogLine($"<color={SVNColors.StatusAdded}>Project renamed to:</color> {newName}");

                    SVNManager manager = svnManager != null ? svnManager : SVNManager.Instance;
                    if (manager?.CurrentProject != null &&
                        string.Equals(NormalizePath(manager.CurrentProject.workingDir), NormalizePath(project.workingDir), StringComparison.OrdinalIgnoreCase))
                    {
                        manager.CurrentProject.projectName = newName;
                        manager.RaiseProjectChanged(manager.CurrentProject);
                    }
                }
                else
                {
                    SVNLogBridge.LogError("Project not found in list.");
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogError($"Rename failed: {ex.Message}");
        }
        finally
        {
            _dataDirty = true;

            int version = _sessionVersion;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && version == _sessionVersion)
                    RefreshList();
            });
        }
    }

    #endregion

    #region Relocate

    public void Button_OpenRelocatePanel(SVNProject project)
    {
        if (project == null || string.IsNullOrEmpty(project.workingDir) || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        _projectToRelocate = project;
        if (relocateNewUrlInput != null)
            relocateNewUrlInput.text = project.repoUrl ?? string.Empty;

        if (relocateProjectSubPanel != null && !relocateProjectSubPanel.activeSelf)
            relocateProjectSubPanel.SetActive(true);
    }

    public void Button_ConfirmRelocate()
    {
        if (_projectToRelocate == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (Interlocked.CompareExchange(ref _isRelocating, 1, 0) == 1)
        {
            SVNLogBridge.LogLine($"<color={SVNColors.StatusDeleted}>>Relocate already in progress...</color>");
            return;
        }

        string newUrl = relocateNewUrlInput?.text?.Trim();

        if (string.IsNullOrWhiteSpace(newUrl))
        {
            SVNLogBridge.LogError("New URL cannot be empty.");
            Interlocked.Exchange(ref _isRelocating, 0);
            return;
        }

        if (string.Equals(newUrl, _projectToRelocate.repoUrl, StringComparison.Ordinal))
        {
            SVNLogBridge.LogLine($"<color={SVNColors.StatusDeleted}>>New URL is the same as current. No changes made.</color>");
            Interlocked.Exchange(ref _isRelocating, 0);
            Button_CancelRelocate();
            return;
        }

        SVNProject projectToRelocate = _projectToRelocate;
        _ = ExecuteRelocateAsync(projectToRelocate, newUrl).ContinueWith(t =>
        {
            Interlocked.Exchange(ref _isRelocating, 0);
            if (t.IsFaulted && t.Exception?.InnerException is not OperationCanceledException)
            {
                string msg = t.Exception.InnerException?.Message ?? "Unknown error";
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogError($"[Relocate] Failed: {msg}");
                });
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

        Button_CancelRelocate();
    }

    public void Button_CancelRelocate()
    {
        _projectToRelocate = null;
        if (relocateProjectSubPanel != null && relocateProjectSubPanel.activeSelf)
            relocateProjectSubPanel.SetActive(false);
    }

    private async Task ExecuteRelocateAsync(SVNProject project, string newUrl)
    {
        try
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            if (!Directory.Exists(project.workingDir))
            {
                SVNLogBridge.LogError($"Working directory not found: {project.workingDir}");
                return;
            }

            if (!Uri.TryCreate(newUrl, UriKind.Absolute, out _))
            {
                SVNLogBridge.LogError("Invalid repository URL format.");
                return;
            }

            if (newUrl.IndexOf('"') >= 0)
            {
                SVNLogBridge.LogError("Repository URL contains invalid characters.");
                return;
            }

            await SvnRunner.RunAsync($"relocate \"{newUrl}\"", project.workingDir).ConfigureAwait(false);
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            SVNLogBridge.LogLine($"<color={SVNColors.StatusAdded}>Relocated successfully to {newUrl}</color>");

            ProjectSettings.UpdateProject(project.workingDir, p => p.repoUrl = newUrl);

            SVNManager manager = svnManager != null ? svnManager : SVNManager.Instance;
            if (manager?.CurrentProject != null &&
                string.Equals(NormalizePath(manager.CurrentProject.workingDir), NormalizePath(project.workingDir), StringComparison.OrdinalIgnoreCase))
            {
                manager.CurrentProject.repoUrl = newUrl;

                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                        manager.SynchronizeConnectionSettings(SVNManager.SettingsSource.None, url: newUrl);
                });
            }

            _dataDirty = true;

            int version = _sessionVersion;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && version == _sessionVersion)
                    RefreshList();
            });
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogError($"Relocate failed: {ex.Message}");
        }
    }

    #endregion

    #region Project Selection

    private void OnProjectSelected(SVNProject project)
    {
        if (project == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!EnsureBound() || !svnManager.isActiveAndEnabled)
            return;

        // Tylko update blokuje przelaczenie. IsProcessing NIE, bo
        // background init i postprocess trzymaja je jeszcze dlugo po
        // zaladowaniu drzewa. Przelaczenie ma je anulowac, nie czekac.
        if (svnManager.IsUpdateRunning)
        {
            SVNLogBridge.LogLine($"<color={SVNColors.StatusDeleted}>>Update is running. Please wait.</color>");
            return;
        }

        // Latest-wins: jedno przelaczenie naraz, nowsze klikniecie
        // podmienia oczekujacy projekt zamiast dokladac kolejna probe
        // LoadProject do kolejki na gate managera.
        lock (_switchGate)
        {
            _pendingProject = project;
            if (_switching)
                return;
            _switching = true;
        }

        // FIX: SwitchLoopAsync wywolane wprost startowalo synchronicznie
        // na main threadzie az do pierwszego await, wiec anulowanie
        // poprzedniego projektu i jego callbacki szly na main threadzie
        // i zawieszaly aplikacje przy kliknieciu. Cala petla idzie w tlo.
        _ = Task.Run(() => SwitchLoopAsync()).ContinueWith(t =>
        {
            if (t.IsFaulted && t.Exception?.InnerException is not OperationCanceledException)
            {
                string msg = t.Exception.InnerException?.Message ?? "Unknown error";
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                        SVNLogBridge.LogError($"[ProjectSelection] Switch failed: {msg}");
                });
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task SwitchLoopAsync()
    {
        while (true)
        {
            SVNProject project;
            lock (_switchGate)
            {
                project = _pendingProject;
                _pendingProject = null;

                if (project == null)
                {
                    _switching = false;
                    return;
                }
            }

            try
            {
                await SwitchToProjectAsync(project).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                    SVNLogBridge.LogError($"[ProjectSelection] Switch failed: {ex.Message}");
            }
        }
    }

    private async Task SwitchToProjectAsync(SVNProject project)
    {
        SVNManager manager = svnManager != null ? svnManager : SVNManager.Instance;
        if (manager == null)
            return;

        // Anuluj prace poprzedniego projektu, bez czekania na semafor.
        manager.CancelProjectScopedWorkForSwitch();

        // Kazdy kawalek czyszczenia UI osobna akcja dispatchera,
        // budzet klatki nie dzieli pojedynczej akcji.
        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
            if (ui == null)
                return;

            SVNLogBridge.LogLine(string.Empty, append: false);

            if (ui.TreeDisplay != null)
                SVNLogBridge.UpdateUIField(ui.TreeDisplay, "<i>Loading changes...</i>", "TREE", append: false);
        });

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            manager.GetModule<SVNRevGraph>()?.ClearGraph();
        });

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            SVNStatus statusModule = manager.GetModule<SVNStatus>();
            statusModule?.ClearCurrentData();
            statusModule?.ClearSVNTreeView();
        });

        _dataDirty = true;

        bool loaded;
        try
        {
            loaded = await manager.LoadProject(project).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown)
                SVNLogBridge.LogError($"[ProjectSelection] OnProjectSelected failed: {ex.Message}");
            return;
        }

        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (!loaded)
        {
            SVNLogBridge.LogError(
                $"[ProjectSelection] '{project.projectName}' could not be loaded — working copy missing/invalid at: {project.workingDir}");

            int version = _sessionVersion;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && version == _sessionVersion)
                    RefreshList();
            });
            return;
        }

        // Nowsze klikniecie czeka w kolejce: nie chowaj panelu,
        // petla przelaczy na tamten projekt.
        lock (_switchGate)
        {
            if (_pendingProject != null)
                return;
        }

        manager.RaiseProjectChanged(project);

        UnityMainThreadDispatcher.Enqueue(() =>
        {
            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && gameObject.activeSelf)
                gameObject.SetActive(false);
        });

        manager.GetModule<SVNSettings>()?.UpdateUIFromManager();

        // Bez post-load RefreshStatus: InitializeActiveProject juz
        // robi status. Duplikat tylko dolaczal do niego albo go
        // anulowal i zaczynal skan od zera.
    }

    #endregion

    #region Add Project

    public void Button_OpenAddProjectPanel()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();

        if (addProjectSubPanel == null)
            return;

        if (!addProjectSubPanel.activeSelf)
            addProjectSubPanel.SetActive(true);

        SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
        if (ui == null)
            return;

        string currentUrl = svnManager?.RepositoryUrl ?? string.Empty;
        string currentKey = svnManager?.CurrentKey ?? string.Empty;

        ui.AddProjectNameInput?.SetTextWithoutNotify(string.Empty);
        ui.AddProjectRepoUrlInput?.SetTextWithoutNotify(currentUrl);
        ui.AddProjectFolderPathInput?.SetTextWithoutNotify(string.Empty);
        ui.AddProjectKeyPathInput?.SetTextWithoutNotify(currentKey);

        AttachAddProjectListeners(ui);
    }

    private void OnAddProjectKeyEndEdit(string key)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || string.IsNullOrWhiteSpace(key))
            return;

        if (!EnsureBound())
            return;

        svnManager.SynchronizeConnectionSettings(SVNManager.SettingsSource.None, key: key);
    }

    public void Button_BrowseDestFolder()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !EnsureBound())
            return;

        svnManager.GetModule<SVNExternal>()?.BrowseDestinationFolderPathAdd();
    }

    public void Button_BrowsePrivateKey()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || !EnsureBound())
            return;

        svnManager.GetModule<SVNExternal>()?.BrowsePrivateKeyPathAdd();
    }

    public void Button_CloseAddProjectPanel()
    {
        DetachAddProjectListeners();
        if (addProjectSubPanel != null && addProjectSubPanel.activeSelf)
            addProjectSubPanel.SetActive(false);
    }

    public void Button_SaveNewProject()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        EnsureBound();
        SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
        if (ui == null)
            return;

        string name = ui.AddProjectNameInput?.text ?? string.Empty;
        string url = ui.AddProjectRepoUrlInput?.text ?? string.Empty;
        string path = ui.AddProjectFolderPathInput?.text ?? string.Empty;
        string key = ui.AddProjectKeyPathInput?.text ?? string.Empty;

        if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
        {
            string auto = SVNProjectNaming.BuildDisplayName(url, path);
            if (string.IsNullOrWhiteSpace(auto))
                auto = GetProjectNameFromUrl(url);

            name = auto;
        }
        else if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(path))
        {
            string before = name;
            name = SVNProjectNaming.EnsureFolderSuffix(name, path);

            if (!string.Equals(before, name, StringComparison.Ordinal))
                SVNLogBridge.LogLine($"<color={SVNColors.Info}>[AddProject]</color> Auto-suffix: \"{before}\" -> \"{name}\"");
        }

        if (!string.IsNullOrWhiteSpace(name) && ui.AddProjectNameInput != null)
            ui.AddProjectNameInput.text = name;

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path))
        {
            SVNLogBridge.LogError("Project name and path are required!");
            return;
        }

        if (!string.IsNullOrWhiteSpace(url) && !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            SVNLogBridge.LogError("Invalid repository URL format.");
            return;
        }

        AddNewProject(name, url, path, key);
    }

    public void OnUrlInputEndEdit(string url)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
        if (ui?.AddProjectNameInput == null)
            return;

        if (!string.IsNullOrWhiteSpace(ui.AddProjectNameInput.text))
            return;

        string path = ui.AddProjectFolderPathInput?.text ?? string.Empty;
        string auto = SVNProjectNaming.BuildDisplayName(url, path);
        if (string.IsNullOrWhiteSpace(auto))
            auto = GetProjectNameFromUrl(url);

        if (!string.IsNullOrWhiteSpace(auto))
            ui.AddProjectNameInput.text = auto;
    }

    private string GetProjectNameFromUrl(string url)
    {
        string name = SVNProjectNaming.FromUrl(url);
        return string.IsNullOrWhiteSpace(name) ? "New Project" : name;
    }

    private void AddNewProject(string name, string url, string path, string key)
    {
        string normalizedPath = NormalizePath(path);

        ProjectSettings.AddOrUpdateProject(normalizedPath, (p, created) =>
        {
            p.projectName = name;
            p.repoUrl = url;
            p.privateKeyPath = key;
            p.lastOpened = DateTime.UtcNow;
        });

        _dataDirty = true;
        RefreshList();
        Button_CloseAddProjectPanel();

        var newProj = new SVNProject
        {
            projectName = name,
            repoUrl = url,
            workingDir = normalizedPath,
            privateKeyPath = key,
            lastOpened = DateTime.UtcNow
        };
        OnProjectSelected(newProj);
    }

    private void OnAddProjectFolderEndEdit(string path)
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown || string.IsNullOrWhiteSpace(path))
            return;

        SVNUI ui = svnUI != null ? svnUI : SVNUI.Instance;
        if (ui?.AddProjectNameInput == null)
            return;

        if (!string.IsNullOrWhiteSpace(ui.AddProjectNameInput.text))
            return;

        string url = ui.AddProjectRepoUrlInput?.text ?? string.Empty;
        string auto = SVNProjectNaming.BuildDisplayName(url, path);
        if (string.IsNullOrWhiteSpace(auto))
            auto = GetProjectNameFromUrl(url);

        if (!string.IsNullOrWhiteSpace(auto))
            ui.AddProjectNameInput.text = auto;
    }

    #endregion

    #region Delete

    public void Button_DeleteProject(SVNProject project)
    {
        if (project == null || _isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        string normalizedDir = NormalizePath(project.workingDir);
        ProjectSettings.DeleteProject(project.workingDir);

        string lastOpened = PlayerPrefs.GetString("SVN_LastOpenedProjectPath", string.Empty);
        if (string.Equals(NormalizePath(lastOpened), normalizedDir, StringComparison.OrdinalIgnoreCase))
            PlayerPrefs.DeleteKey("SVN_LastOpenedProjectPath");

        _dataDirty = true;
        RefreshList();
    }

    #endregion
}
