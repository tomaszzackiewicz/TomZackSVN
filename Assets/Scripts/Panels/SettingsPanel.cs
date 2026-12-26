using SVN.Core;
using UnityEngine;

public class SettingsPanel : MonoBehaviour
{
    private SVNUI svnUI;
    private SVNManager svnManager;

    private void OnEnable()
    {
        svnUI = SVNUI.Instance;
        svnManager = SVNManager.Instance;

        // === FIX: null-safe (panel może włączyć się przed inicjalizacją managera).
        GetSettingsModule()?.UpdateUIFromManager();
    }

    private SVNSettings GetSettingsModule()
    {
        if (svnManager == null) svnManager = SVNManager.Instance;

        var module = svnManager?.GetModule<SVNSettings>();

        if (module == null)
            SVNLogBridge.LogError("[SettingsPanel] SVNSettings module is not available.");

        return module;
    }

    public void Button_SaveWorkingDir() { var m = GetSettingsModule(); if (m != null) m.SaveWorkingDir(); }
    public void Button_SaveRepoUrl() { var m = GetSettingsModule(); if (m != null) m.SaveRepoUrl(); }
    public void Button_SaveSSHKeyPath() { var m = GetSettingsModule(); if (m != null) m.SaveSSHKeyPath(); }
    public void Button_SaveMergeEditorPath() { var m = GetSettingsModule(); if (m != null) m.SaveMergeEditorPath(); }
    public void Button_SaveDiffToolPath() { var m = GetSettingsModule(); if (m != null) m.SaveDiffToolPath(); }
    public void Button_SaveResolveToolPath() { var m = GetSettingsModule(); if (m != null) m.SaveResolveToolPath(); }
    public void Button_SaveBlameToolPath() { var m = GetSettingsModule(); if (m != null) m.SaveBlameToolPath(); }

    // === Path Settings ===
    public void Button_SavePaths() { var m = GetSettingsModule(); if (m != null) m.SavePaths(); }
    public void Button_DetectPaths() { var m = GetSettingsModule(); if (m != null) m.DetectPaths(); }
    public void Button_ValidateAncestry() { var m = GetSettingsModule(); if (m != null) m.ValidateAncestry(); }
}