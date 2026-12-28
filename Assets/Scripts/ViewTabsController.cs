using System;
using SVN.Core;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class ViewTabsController : MonoBehaviour
{
    public GameObject localChangesPanel;
    public GameObject repoBrowserPanel;

    public Button tabLocalBtn;
    public Button tabRepoBtn;

    private bool _isDestroyed;

    private void Awake()
    {
        _isDestroyed = false;
    }

    private void OnEnable()
    {
        _isDestroyed = false;
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
    }

    private void Start()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        Button_ShowLocalChanges();
    }

    public void Button_ShowLocalChanges()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        if (localChangesPanel != null && !localChangesPanel.activeSelf)
            localChangesPanel.SetActive(true);

        if (repoBrowserPanel != null && repoBrowserPanel.activeSelf)
            repoBrowserPanel.SetActive(false);

        SetButtonTextColor(tabLocalBtn, Color.white);
        SetButtonTextColor(tabRepoBtn, Color.black);
    }

    public void Button_ShowRepoBrowser()
    {
        if (_isDestroyed || SVNLogBridge.IsShuttingDown)
            return;

        bool wasInactive = repoBrowserPanel != null && !repoBrowserPanel.activeSelf;

        if (localChangesPanel != null && localChangesPanel.activeSelf)
            localChangesPanel.SetActive(false);

        if (repoBrowserPanel != null && !repoBrowserPanel.activeSelf)
            repoBrowserPanel.SetActive(true);

        SetButtonTextColor(tabLocalBtn, Color.black);
        SetButtonTextColor(tabRepoBtn, Color.white);

        // Ładuj drzewo dopiero przy pierwszym wejściu na zakładkę.
        if (wasInactive)
        {
            try
            {
                SVNRepoBrowser.NotifyTabOpened();
            }
            catch (Exception ex)
            {
                try { SVNLogBridge.LogException(ex); }
                catch { }
            }
        }
    }

    private static void SetButtonTextColor(Button btn, Color color)
    {
        if (btn == null)
            return;

        TMP_Text tmpText = btn.GetComponentInChildren<TMP_Text>(true);
        if (tmpText != null)
        {
            tmpText.color = color;
            return;
        }

        Text legacyText = btn.GetComponentInChildren<Text>(true);
        if (legacyText != null)
        {
            legacyText.color = color;
        }
    }
}
