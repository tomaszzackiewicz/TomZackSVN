using System;
using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    public class SVNUI : MonoBehaviour
    {
        public static SVNUI Instance { get; private set; }
        public SVNManager SvnManager;

        [Header("Tooltip")]
        [SerializeField] private TextMeshProUGUI tooltipText;
        [Header("Logs")]
        [SerializeField] private TextMeshProUGUI logText;
        [SerializeField] private TMP_InputField logCountInputField;
        [SerializeField] private TextMeshProUGUI checkoutConsoleText;
        [SerializeField] private TextMeshProUGUI outputText;
        [Header("Add New Project Settings (Popup)")]
        [SerializeField] private TMP_InputField addProjectNameInput;
        [SerializeField] private TMP_InputField addProjectRepoUrlInput;
        [SerializeField] private TMP_InputField addProjectFolderPathInput;
        [SerializeField] private TMP_InputField addProjectKeyPathInput;
        [Header("Add Repo Settings")]
        [SerializeField] private TMP_InputField loadRepoUrlInput = null;
        [SerializeField] private TMP_InputField loadDestFolderInput;
        [SerializeField] private TMP_InputField loadPrivateKeyInput = null;
        [Header("Checkout Settings")]
        [SerializeField] private TMP_InputField checkoutRepoUrlInput;
        [SerializeField] private TMP_InputField checkoutDestFolderInput;
        [SerializeField] private TMP_InputField checkoutPrivateKeyInput;
        [SerializeField] private TextMeshProUGUI checkoutStatusInfoText;
        [SerializeField] private TextMeshProUGUI checkoutedFilesText;
        [Header("Branching & Tagging")]
        [SerializeField] private TextMeshProUGUI mergeConsoleText;
        [SerializeField] private TMP_InputField revisionInput;
        [SerializeField] private TMP_InputField mergeSourceInput;
        [SerializeField] private TMP_InputField branchNameInput;
        [SerializeField] private TMP_InputField branchCommitMsgInput;
        [SerializeField] private TMP_Dropdown typeSelector;
        [SerializeField] private TMP_Dropdown branchesDropdown;
        [SerializeField] private TMP_Dropdown tagsDropdown;
        [SerializeField] private TMP_Dropdown mergeBranchesDropdown;
        [SerializeField] private TextMeshProUGUI branchTagConsoleText;
        [SerializeField] private Transform mergeFilesContainer;
        [SerializeField] private MergeFileItem mergeFileItemPrefab;
        [SerializeField] private TMP_InputField branchSourcePathInput;
        [SerializeField] private Toggle ignoreAncestryToggle;
        [SerializeField] private TMP_InputField mergeCherryPickRevisionInput;
        [SerializeField] private TMP_InputField settingsAdditionalBranchPatternsInput;
        [SerializeField] private TMP_InputField settingsAdditionalTagPatternsInput;
        [Header("Status Info")]
        [SerializeField] private TextMeshProUGUI statusInfoText;
        [SerializeField] private TMP_InputField commitMessageInput;
        [SerializeField] private TMP_InputField filterTreeViewInput;
        [SerializeField] private SvnTreeView svnTreeView;
        [SerializeField] private SvnTreeView svnCommitTreeDisplay;
        [Header("Ignored")]
        [SerializeField] private TextMeshProUGUI ignoredText;
        [Header("Commit")]
        [SerializeField] private TextMeshProUGUI commitSizeText;
        [SerializeField] private TextMeshProUGUI commitTreeDisplay;
        [SerializeField] private TextMeshProUGUI commitStatsText;
        [SerializeField] private TextMeshProUGUI commitConsoleContent;
        [SerializeField] private Slider operationProgressBar;
        [SerializeField] private TextMeshProUGUI commitCurrentFileText;
        [SerializeField] private Toggle showUnversionedToggle;
        [Header("Loading Indicator")]
        [SerializeField] private TextMeshProUGUI treeDisplay;
        [SerializeField] private TextMeshProUGUI statsText;
        [SerializeField] private GameObject conflictGroup;
        [Header("Settings UI")]
        [SerializeField] private TMP_InputField settingsRepoUrlInput;
        [SerializeField] private TMP_InputField settingsWorkingDirInput;
        [SerializeField] private TMP_InputField settingsSshKeyPathInput;
        [SerializeField] private TMP_InputField settingsMergeToolPathInput;
        [SerializeField] private TMP_InputField settingsResolveToolPathInput;
        [SerializeField] private TMP_InputField settingsDiffToolPathInput;
        [SerializeField] private TMP_InputField settingsBlameToolPathInput;
        [Header("Terminal")]
        [SerializeField] private TMP_InputField terminalInputField;
        [SerializeField] private TextMeshProUGUI terminalConsoleOutput;
        [SerializeField] private ScrollRect logScrollRect;
        [Header("Shelves")]
        [SerializeField] private TMP_InputField shelfNameInput;
        [SerializeField] private ScrollRect shelfListContainer;
        [SerializeField] private GameObject shelfItemPrefab;
        [Header("Locks")]
        [SerializeField] private Transform locksContainer;
        [SerializeField] private TextMeshProUGUI stealLocksConsole;
        [SerializeField] private TMP_InputField lockCommentInput;
        [Header("Notifications")]
        [SerializeField] private GameObject notificationPanel;
        [SerializeField] private TextMeshProUGUI notificationText;
        [Header("Resolve")]
        [SerializeField] private TMP_InputField resolveTargetFileInput;
        [SerializeField] private TextMeshProUGUI resolveConsoleContent;
        [SerializeField] private TextMeshProUGUI resolveLogConsole;
        [SerializeField] private GameObject conflictPrefab = null;
        [Header("Clean")]
        [SerializeField] private TextMeshProUGUI cleanText;
        [Header("Diff Panel References")]
        [SerializeField] private TMP_InputField diffTargetFileInput;
        [SerializeField] private TextMeshProUGUI diffConsoleText;
        [Header("Blame Panel References")]
        [SerializeField] private TMP_InputField blameTargetFileInput;
        [SerializeField] private TextMeshProUGUI blameDisplayArea;
        [SerializeField] private TextMeshProUGUI blameConsoleText;
        [Header("Revision Graph")]
        [SerializeField] private Transform graphContainer;
        [SerializeField] public GameObject graphItemPrefab;
        [SerializeField] private List<SvnTreeView> svnTreeViews = new List<SvnTreeView>();
        [Header("Repo Browser (Server Files)")]
        [SerializeField] private Transform repoBrowserContentRoot;
        [SerializeField] private GameObject repoBrowserItemPrefab;
        [SerializeField] private TextMeshProUGUI repoBrowserCurrentPathText;
        [SerializeField] private TMP_InputField repoBrowserFilterInput;
        [Header("Lock References")]
        [SerializeField] private TextMeshProUGUI lockDisplayArea;
        [Header("Revision References")]
        [SerializeField] private TMP_InputField updateRevisionInput;
        [SerializeField] private TextMeshProUGUI revisionDisplayArea;
        [SerializeField] private TMP_InputField revisionFilePathInput;
        [Header("Snapshot")]
        [SerializeField] private Toggle snapshotUnversionedOnlyToggle;
        [Header("Path Settings")]
        [SerializeField] private TMP_InputField settingsRepoRootUrlInput;
        [SerializeField] private TMP_InputField settingsLayoutRootInput;
        [SerializeField] private TMP_InputField settingsWcAnchorInput;
        [SerializeField] private TMP_InputField settingsTrunkPathInput;
        [SerializeField] private TMP_InputField settingsBranchesPathInput;
        [SerializeField] private TMP_InputField settingsTagsPathInput;
        [Header("Path Status (Branch/Merge)")]
        [SerializeField] private TextMeshProUGUI branchPathStatusText;
        [SerializeField] private TextMeshProUGUI mergePathStatusText;
        [SerializeField] private Button branchOpenPathSettingsButton;
        [SerializeField] private Button mergeOpenPathSettingsButton;

        private Coroutine _notificationCoroutine;
        private bool _isDestroyed;
        private bool _toggleListenerAttached;

        public TextMeshProUGUI TooltipText => tooltipText;
        public TextMeshProUGUI LogText => logText;
        public TMP_InputField LogCountInputField => logCountInputField;
        public TextMeshProUGUI CheckoutConsoleText => checkoutConsoleText;
        public TMP_InputField AddProjectNameInput => addProjectNameInput;
        public TMP_InputField AddProjectRepoUrlInput => addProjectRepoUrlInput;
        public TMP_InputField AddProjectFolderPathInput => addProjectFolderPathInput;
        public TMP_InputField AddProjectKeyPathInput => addProjectKeyPathInput;
        public TMP_InputField LoadRepoUrlInput => loadRepoUrlInput;
        public TMP_InputField LoadDestFolderInput => loadDestFolderInput;
        public TMP_InputField LoadPrivateKeyInput => loadPrivateKeyInput;
        public TMP_InputField CheckoutRepoUrlInput => checkoutRepoUrlInput;
        public TMP_InputField CheckoutDestFolderInput => checkoutDestFolderInput;
        public TMP_InputField CheckoutPrivateKeyInput => checkoutPrivateKeyInput;
        public TextMeshProUGUI CheckoutStatusInfoText => checkoutStatusInfoText;
        public TextMeshProUGUI CheckoutedFilesText => checkoutedFilesText;
        public TextMeshProUGUI MergeConsoleText => mergeConsoleText;
        public TMP_InputField RevisionInput => revisionInput;
        public TMP_InputField MergeSourceInput => mergeSourceInput;
        public TMP_InputField BranchNameInput => branchNameInput;
        public TMP_InputField BranchCommitMsgInput => branchCommitMsgInput;
        public TMP_Dropdown TypeSelector => typeSelector;
        public TMP_Dropdown BranchesDropdown => branchesDropdown;
        public TMP_Dropdown TagsDropdown => tagsDropdown;
        public TMP_Dropdown MergeBranchesDropdown => mergeBranchesDropdown;
        public TextMeshProUGUI BranchTagConsoleText => branchTagConsoleText;
        public Transform MergeFilesContainer => mergeFilesContainer;
        public MergeFileItem MergeFileItemPrefab => mergeFileItemPrefab;
        public TMP_InputField BranchSourcePathInput => branchSourcePathInput;
        public Toggle IgnoreAncestryToggle => ignoreAncestryToggle;
        public TMP_InputField MergeCherryPickRevisionInput => mergeCherryPickRevisionInput;
        public TMP_InputField SettingsAdditionalBranchPatternsInput => settingsAdditionalBranchPatternsInput;
        public TMP_InputField SettingsAdditionalTagPatternsInput => settingsAdditionalTagPatternsInput;
        public TextMeshProUGUI StatusInfoText => statusInfoText;
        public TMP_InputField CommitMessageInput => commitMessageInput;
        public TMP_InputField FilterTreeViewInput => filterTreeViewInput;
        public SvnTreeView SvnTreeView => svnTreeView;
        public SvnTreeView SVNCommitTreeDisplay => svnCommitTreeDisplay;
        public TextMeshProUGUI IgnoredText => ignoredText;
        public TextMeshProUGUI CommitSizeText => commitSizeText;
        public TextMeshProUGUI TreeDisplay
        {
            get => treeDisplay;
            set => treeDisplay = value;
        }
        public TextMeshProUGUI CommitTreeDisplay
        {
            get => commitTreeDisplay;
            set => commitTreeDisplay = value;
        }
        public TextMeshProUGUI StatsText => statsText;
        public TextMeshProUGUI CommitStatsText => commitStatsText;
        public TextMeshProUGUI CommitConsoleContent => commitConsoleContent;
        public TextMeshProUGUI OutputText => outputText;
        public Slider OperationProgressBar => operationProgressBar;
        public TextMeshProUGUI CommitCurrentFileText => commitCurrentFileText;
        public Toggle ShowUnversionedToggle => showUnversionedToggle;
        public GameObject ConflictGroup => conflictGroup;
        public TMP_InputField SettingsRepoUrlInput => settingsRepoUrlInput;
        public TMP_InputField SettingsWorkingDirInput => settingsWorkingDirInput;
        public TMP_InputField SettingsSshKeyPathInput => settingsSshKeyPathInput;
        public TMP_InputField SettingsResolveToolPathInput => settingsResolveToolPathInput;
        public TMP_InputField SettingsMergeToolPathInput => settingsMergeToolPathInput;
        public TMP_InputField SettingsDiffToolPathInput => settingsDiffToolPathInput;
        public TMP_InputField SettingsBlameToolPathInput => settingsBlameToolPathInput;
        public TMP_InputField TerminalInputField => terminalInputField;
        public TextMeshProUGUI TerminalConsoleOutput => terminalConsoleOutput;
        public ScrollRect LogScrollRect => logScrollRect;
        public TMP_InputField ShelfNameInput => shelfNameInput;
        public ScrollRect ShelfListContainer => shelfListContainer;
        public GameObject ShelfItemPrefab => shelfItemPrefab;
        public Transform LocksContainer => locksContainer;
        public TextMeshProUGUI StealLocksConsole => stealLocksConsole;
        public TMP_InputField LockCommentInput => lockCommentInput;
        public TMP_InputField ResolveTargetFileInput => resolveTargetFileInput;
        public TextMeshProUGUI ResolveConsoleContent => resolveConsoleContent;
        public TextMeshProUGUI ResolveLogConsole => resolveLogConsole;
        public GameObject ConflictPrefab => conflictPrefab;
        public TextMeshProUGUI CleanText => cleanText;
        public TMP_InputField DiffTargetFileInput => diffTargetFileInput;
        public TextMeshProUGUI DiffConsoleText => diffConsoleText;
        public TMP_InputField BlameTargetFileInput => blameTargetFileInput;
        public TextMeshProUGUI BlameDisplayArea => blameDisplayArea;
        public TextMeshProUGUI BlameConsoleText => blameConsoleText;
        public Transform GraphContainer => graphContainer;
        public GameObject GraphItemPrefab => graphItemPrefab;
        public List<SvnTreeView> SVNTreeViews => svnTreeViews;
        public Transform RepoBrowserContentRoot => repoBrowserContentRoot;
        public GameObject RepoBrowserItemPrefab => repoBrowserItemPrefab;
        public TextMeshProUGUI RepoBrowserCurrentPathText => repoBrowserCurrentPathText;
        public TMP_InputField RepoBrowserFilterInput => repoBrowserFilterInput;
        public TextMeshProUGUI LockDisplayArea => lockDisplayArea;
        public TMP_InputField UpdateRevisionInput => updateRevisionInput;
        public TextMeshProUGUI RevisionDisplayArea => revisionDisplayArea;
        public TMP_InputField RevisionFilePathInput => revisionFilePathInput;
        public Toggle SnapshotUnversionedOnlyToggle => snapshotUnversionedOnlyToggle;
        public TMP_InputField SettingsRepoRootUrlInput => settingsRepoRootUrlInput;
        public TMP_InputField SettingsLayoutRootInput => settingsLayoutRootInput;
        public TMP_InputField SettingsWcAnchorInput => settingsWcAnchorInput;
        public TMP_InputField SettingsTrunkPathInput => settingsTrunkPathInput;
        public TMP_InputField SettingsBranchesPathInput => settingsBranchesPathInput;
        public TMP_InputField SettingsTagsPathInput => settingsTagsPathInput;
        public TextMeshProUGUI BranchPathStatusText => branchPathStatusText;
        public TextMeshProUGUI MergePathStatusText => mergePathStatusText;
        public Button BranchOpenPathSettingsButton => branchOpenPathSettingsButton;
        public Button MergeOpenPathSettingsButton => mergeOpenPathSettingsButton;

        private SVNManager ResolveManager() => SvnManager != null ? SvnManager : (SvnManager = SVNManager.Instance);

        private void Awake()
        {
            _isDestroyed = false;

            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }

            Instance = this;
        }

        private void OnEnable()
        {
            _isDestroyed = false;
            AttachToggleListener();
        }

        private void OnDisable()
        {
            StopNotificationCoroutine();
            DetachToggleListener();
        }

        private void Start()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            AttachToggleListener();

            if (ShowUnversionedToggle != null)
            {
                SVNStatus statusModule = ResolveManager()?.GetModule<SVNStatus>();
                if (statusModule != null)
                    ShowUnversionedToggle.SetIsOnWithoutNotify(statusModule.ShowUnversionedFiles);
            }
        }

        private void OnToggleUnversioned(bool show)
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            SVNManager manager = ResolveManager();
            SVNStatus statusModule = manager?.GetModule<SVNStatus>();
            if (statusModule != null)
            {
                statusModule.ShowUnversionedFiles = show;

                if (!string.IsNullOrEmpty(manager?.WorkingDir))
                {
                    try { statusModule.ShowOnlyModified(); }
                    catch (Exception ex) { LogExceptionSafe(ex); }
                }
            }

            if (!SVNLogBridge.IsShuttingDown)
            {
                try
                {
                    SVNLogBridge.LogLine(show
                        ? $"<color={SVNColors.Warning}>Unversioned files visible.</color>"
                        : $"<color={SVNColors.Warning}>Unversioned files hidden (folders only).</color>");
                }
                catch { }
            }
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            StopNotificationCoroutine();
            DetachToggleListener();

            if (Instance == this)
                Instance = null;
        }

        public void ShowNotificationWithTimer(string message, float delay = 5f)
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            if (notificationPanel == null || notificationText == null)
                return;

            notificationText.text = message ?? string.Empty;
            if (!notificationPanel.activeSelf)
                notificationPanel.SetActive(true);

            StopNotificationCoroutine();

            if (!isActiveAndEnabled)
                return;

            float safeDelay = delay > 0f ? delay : 0f;
            _notificationCoroutine = StartCoroutine(HideNotificationAfterDelay(safeDelay));
        }

        private IEnumerator HideNotificationAfterDelay(float delay)
        {
            if (delay > 0f)
                yield return new WaitForSeconds(delay);

            if (!_isDestroyed && !SVNLogBridge.IsShuttingDown && notificationPanel != null && notificationPanel.activeSelf)
                notificationPanel.SetActive(false);

            _notificationCoroutine = null;
        }

        private void StopNotificationCoroutine()
        {
            if (_notificationCoroutine == null)
                return;

            try { StopCoroutine(_notificationCoroutine); }
            catch { }
            finally { _notificationCoroutine = null; }
        }

        private void AttachToggleListener()
        {
            if (_toggleListenerAttached || ShowUnversionedToggle == null)
                return;

            ShowUnversionedToggle.onValueChanged.AddListener(OnToggleUnversioned);
            _toggleListenerAttached = true;
        }

        private void DetachToggleListener()
        {
            if (!_toggleListenerAttached)
                return;

            if (ShowUnversionedToggle != null)
            {
                try { ShowUnversionedToggle.onValueChanged.RemoveListener(OnToggleUnversioned); }
                catch { }
            }

            _toggleListenerAttached = false;
        }

        public void OnTreeViewFilterChanged(string value)
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            SvnTreeView treeView = SvnTreeView;
            if (treeView != null)
            {
                try { treeView.FilterTree(value); }
                catch (Exception ex) { LogExceptionSafe(ex); }
            }
        }

        private static void LogExceptionSafe(Exception ex)
        {
            if (SVNLogBridge.IsShuttingDown || ex == null)
                return;

            try { SVNLogBridge.LogException(ex); }
            catch { }
        }
    }
}
