using UnityEngine;
using TMPro;
using System.Threading.Tasks;

public class SVNFileItem : MonoBehaviour
{
    [SerializeField] private TextMeshProUGUI fileText;

    private string fullPath;
    private long revision;
    private SVN.Core.SVNManager svnManager;
    private bool isHeader;

    private float lastClickTime = -10f;
    private const float doubleClickThreshold = 0.3f;

    public void Setup(string statusTag, string path, string color, long rev,
                      SVN.Core.SVNManager mgr, string displayPath = null,
                      bool header = false)
    {
        fullPath = path?.Trim() ?? "";
        revision = rev;
        svnManager = mgr;
        isHeader = header;
        lastClickTime = -10f;

        if (fileText == null) return;

        string display = string.IsNullOrEmpty(displayPath) ? fullPath : displayPath;
        fileText.text = header
            ? $"<color={color}>{display}</color>"
            : $"<color={color}><b>{statusTag}</b></color> {display}";
    }

    public void Button_OpenFile()
    {
        if (isHeader) return;
        _ = OpenFileAsync();
    }

    public void OpenFile() => Button_OpenFile();

    private async Task OpenFileAsync()
    {
        if (Time.realtimeSinceStartup - lastClickTime <= doubleClickThreshold)
        {
            lastClickTime = -10f;
            if (svnManager == null || string.IsNullOrEmpty(fullPath)) return;

            try { await svnManager.CatAndOpenFile(fullPath, revision); }
            catch (System.Exception ex)
            {
                SVN.Core.SVNLogBridge.LogError($"[SVNFileItem] Open failed: {ex.Message}");
            }
        }
        else
        {
            lastClickTime = Time.realtimeSinceStartup;
        }
    }
}