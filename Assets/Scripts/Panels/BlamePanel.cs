using SVN.Core;
using UnityEngine;
using UnityEngine.UI;

public class BlamePanel : MonoBehaviour
{
    [SerializeField] private Button openReportButton;
    [SerializeField] private Button backToSnapshotsButton;

    private SVNUI svnUI;
    private SVNManager svnManager;
    private SvnTreeElement _snapshotElement;

    private void Start()
    {
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;
        svnManager?.GetModule<SVNLoad>()?.UpdateUIFromManager();

        if (backToSnapshotsButton != null)
            backToSnapshotsButton.gameObject.SetActive(false);
    }

    public void OpenForSnapshotElement(SvnTreeElement element, bool runImmediately = true)
    {
        _snapshotElement = element;
        gameObject.SetActive(true);

        if (backToSnapshotsButton != null)
            backToSnapshotsButton.gameObject.SetActive(element != null);

        if (element == null || svnUI?.BlameTargetFileInput == null)
            return;

        svnUI.BlameTargetFileInput.text = element.FullPath;
        if (runImmediately)
            Button_Blame();
    }

    public void Button_BrowseBlameFile()
        => svnManager?.GetModule<SVNExternal>()?.BrowseBlameFilePath();

    public void Button_Blame()
        => svnManager?.GetModule<SVNBlame>()?.ExecuteBlame();

    public void Button_OpenReport()
        => svnManager?.GetModule<SVNBlame>()?.OpenLastReport();

    public void Button_BackToSnapshots()
    {
        gameObject.SetActive(false);
        if (_snapshotElement != null)
            FileSnapshotPanel.GetOrFind()?.OpenForElement(_snapshotElement, Input.mousePosition);
    }
}
