using System;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    // FIX: Awake ma wykonac sie przed Awake/OnEnable paneli,
    // zeby zamkniecie paneli w Awake zapobieglo ich inicjalizacji
    // na starcie, nawet jesli ktos wlaczy je w hierarchii sceny.
    [DefaultExecutionOrder(-1000)]
    public class PanelHandler : MonoBehaviour
    {
        [SerializeField] private GameObject helpPanel = null;
        [SerializeField] private GameObject resolvePanel = null;
        [SerializeField] private GameObject settingsPanel = null;
        [SerializeField] private GameObject branchPanel = null;
        [SerializeField] private GameObject mergePanel = null;
        [SerializeField] private GameObject commitPanel = null;
        [SerializeField] private GameObject checkoutPanel = null;
        [SerializeField] private GameObject loadPanel = null;
        [SerializeField] private GameObject projectSelectionPanel = null;
        [SerializeField] private GameObject ignoredPanel = null;
        [SerializeField] private GameObject shelvePanel = null;
        [SerializeField] private GameObject stealPanel = null;
        [SerializeField] private GameObject diffPanel = null;
        [SerializeField] private GameObject blamePanel = null;
        [SerializeField] private GameObject revGraphPanel = null;
        [SerializeField] private GameObject cleanPanel = null;
        [SerializeField] private GameObject lockPanel = null;
        [SerializeField] private GameObject revisionPanel = null;
        [SerializeField] private GameObject snapshotPanel = null;

        private SVNUI svnUI;
        private SVNManager svnManager;
        private bool _isDestroyed;

        private SVNUI GetUi() => svnUI != null ? svnUI : (svnUI = SVNUI.Instance);
        private SVNManager GetManager() => svnManager != null ? svnManager : (svnManager = SVNManager.Instance);

        private void Awake()
        {
            _isDestroyed = false;
            svnUI = SVNUI.Instance;
            svnManager = SVNManager.Instance;

            // FIX: bylo w Start, czyli po Awake/OnEnable wszystkich
            // paneli aktywnych w scenie. Teraz panele zamykaja sie
            // zanim ich komponenty zdaza sie zainicjalizowac.
            // SVNUI/SVNManager moga jeszcze nie istniec, dlatego
            // metody Close musza dzialac na samych referencjach
            // serializowanych i getterach z null-checkiem.
            ResetAllPanels();
        }

        private void OnEnable()
        {
            _isDestroyed = false;
        }

        private void Start()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown)
                return;

            svnUI = SVNUI.Instance;
            svnManager = SVNManager.Instance;

            // FIX: usuniety PrepareRevGraphOnStart. Wlaczal panel
            // grafu po dwoch klatkach i wymuszal layout wszystkich
            // canvasow tylko po to, zeby zaraz go wylaczyc.
            // Button_OpenRevGraph przebudowuje layout przy otwarciu.
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
        }

        private void ResetAllPanels()
        {
            Button_CloseHelp();
            Button_CloseResolve();
            Button_CloseSettings();
            Button_CloseBranch();
            Button_CloseMerge();
            Button_CloseCommit();
            Button_CloseCheckout();
            Button_CloseLoad();
            Button_CloseProjectSelection();
            Button_CloseIgnored();
            Button_CloseShelve();
            Button_CloseSteal();
            Button_CloseDiff();
            Button_CloseBlame();
            Button_CloseRevGraph();
            Button_CloseClean();
            Button_CloseLock();
            Button_CloseRevision();
            Button_CloseSnapshot();
        }

        private static void SetPanelActive(GameObject panel, bool active)
        {
            if (panel != null && panel.activeSelf != active)
                panel.SetActive(active);
        }

        private static void ForceRebuildLayout(GameObject panel)
        {
            if (panel == null)
                return;

            // FIX: bez Canvas.ForceUpdateCanvases(), ktore wymuszalo
            // layout kazdego canvasa w scenie. Wystarczy sam panel.
            RectTransform rt = panel.GetComponent<RectTransform>();
            if (rt != null)
                LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
        }

        // ============================================================
        //  SNAPSHOT
        // ============================================================
        public void Button_OpenSnapshot()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(snapshotPanel, true);
        }

        public void Button_CloseSnapshot()
        {
            SetPanelActive(snapshotPanel, false);
        }

        // ============================================================
        //  REV GRAPH
        // ============================================================
        public void Button_OpenRevGraph()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();

            if (revGraphPanel == null) return;

            SetPanelActive(revGraphPanel, true);
            ForceRebuildLayout(revGraphPanel);
        }

        public void Button_CloseRevGraph()
        {
            SetPanelActive(revGraphPanel, false);
        }

        // ============================================================
        //  HELP
        // ============================================================
        public void Button_OpenHelp()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(helpPanel, true);
        }

        public void Button_CloseHelp()
        {
            SetPanelActive(helpPanel, false);
        }

        // ============================================================
        //  RESOLVE
        // ============================================================
        public void Button_OpenResolve()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();

            if (resolvePanel != null)
            {
                SetPanelActive(resolvePanel, true);
                try { GetManager()?.GetModule<SVNResolve>()?.AutoRefreshConflictList(); }
                catch (Exception ex) { LogExceptionSafe(ex); }
            }
        }

        public void Button_CloseResolve()
        {
            SetPanelActive(resolvePanel, false);
        }

        // ============================================================
        //  SETTINGS
        // ============================================================
        public void Button_OpenSettings()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(settingsPanel, true);
        }

        public void Button_CloseSettings()
        {
            SetPanelActive(settingsPanel, false);
        }

        // ============================================================
        //  BRANCH
        // ============================================================
        public void Button_OpenBranch()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(branchPanel, true);
        }

        public void Button_CloseBranch()
        {
            SetPanelActive(branchPanel, false);
        }

        // ============================================================
        //  MERGE
        // ============================================================
        public void Button_OpenMerge()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(mergePanel, true);
        }

        public void Button_CloseMerge()
        {
            SetPanelActive(mergePanel, false);
        }

        // ============================================================
        //  COMMIT
        // ============================================================
        public void Button_OpenCommit()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();

            if (commitPanel != null)
            {
                SetPanelActive(commitPanel, true);
                try { GetManager()?.GetModule<SVNStatus>()?.ShowOnlyModified(); }
                catch (Exception ex) { LogExceptionSafe(ex); }
            }
        }

        public void Button_CloseCommit()
        {
            SetPanelActive(commitPanel, false);

            // FIX: czyscimy tylko, gdy jest co czyscic. Wczesniej
            // kazde otwarcie dowolnego panelu przypisywalo pusty
            // tekst do TMP i brudzilo layout.
            SVNUI ui = GetUi();
            if (ui != null && ui.CommitConsoleContent != null &&
                ui.CommitConsoleContent.text.Length > 0)
                ui.CommitConsoleContent.text = string.Empty;
        }

        // ============================================================
        //  CHECKOUT
        // ============================================================
        public void Button_OpenCheckout()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(checkoutPanel, true);
        }

        public void Button_CloseCheckout()
        {
            SetPanelActive(checkoutPanel, false);
        }

        // ============================================================
        //  LOAD
        // ============================================================
        public void Button_OpenLoad()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(loadPanel, true);
        }

        public void Button_CloseLoad()
        {
            SetPanelActive(loadPanel, false);
        }

        // ============================================================
        //  PROJECT SELECTION
        // ============================================================
        public void Button_OpenProjectSelection()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();

            SVNManager manager = GetManager();
            var panelComponent = manager != null ? manager.ProjectSelectionPanel : null;

            GameObject panelObject = projectSelectionPanel;
            if (panelObject == null && panelComponent != null)
                panelObject = panelComponent.gameObject;

            SetPanelActive(panelObject, true);

            try { panelComponent?.RefreshList(); }
            catch (Exception ex) { LogExceptionSafe(ex); }
        }

        public void Button_CloseProjectSelection()
        {
            SVNManager manager = GetManager();
            var panelComponent = manager != null ? manager.ProjectSelectionPanel : null;

            if (projectSelectionPanel != null)
                SetPanelActive(projectSelectionPanel, false);
            else if (panelComponent != null)
                SetPanelActive(panelComponent.gameObject, false);
        }

        // ============================================================
        //  IGNORED
        // ============================================================
        public void Button_OpenIgnored()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(ignoredPanel, true);
        }

        public void Button_CloseIgnored()
        {
            SetPanelActive(ignoredPanel, false);
        }

        // ============================================================
        //  SHELVE
        // ============================================================
        public void Button_OpenShelve()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();

            if (shelvePanel != null)
            {
                SetPanelActive(shelvePanel, true);
                try { GetManager()?.GetModule<SVNShelve>()?.RefreshShelvesUI(); }
                catch (Exception ex) { LogExceptionSafe(ex); }
            }
        }

        public void Button_CloseShelve()
        {
            SetPanelActive(shelvePanel, false);
        }

        // ============================================================
        //  STEAL
        // ============================================================
        public void Button_OpenSteal()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(stealPanel, true);
        }

        public void Button_CloseSteal()
        {
            SetPanelActive(stealPanel, false);
        }

        // ============================================================
        //  DIFF
        // ============================================================
        public void Button_OpenDiff()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(diffPanel, true);
        }

        public void Button_CloseDiff()
        {
            SetPanelActive(diffPanel, false);
        }

        // ============================================================
        //  BLAME
        // ============================================================
        public void Button_OpenBlame()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(blamePanel, true);
        }

        public void Button_CloseBlame()
        {
            SetPanelActive(blamePanel, false);
        }

        // ============================================================
        //  CLEAN
        // ============================================================
        public void Button_OpenClean()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(cleanPanel, true);
        }

        public void Button_CloseClean()
        {
            SetPanelActive(cleanPanel, false);
        }

        // ============================================================
        //  LOCK
        // ============================================================
        public void Button_OpenLock()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(lockPanel, true);
        }

        public void Button_CloseLock()
        {
            SetPanelActive(lockPanel, false);
        }

        // ============================================================
        //  REVISION
        // ============================================================
        public void Button_OpenRevision()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            ResetAllPanels();
            SetPanelActive(revisionPanel, true);
        }

        public void Button_CloseRevision()
        {
            SetPanelActive(revisionPanel, false);
        }

        // ============================================================
        //  EXIT
        // ============================================================
        public void Button_Exit()
        {
            try { SvnProcessTracker.KillAll(); }
            catch { }

#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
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