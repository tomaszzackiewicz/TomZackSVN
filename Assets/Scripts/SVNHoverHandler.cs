using SVN.Core;
using UnityEngine;
using UnityEngine.EventSystems;

public class SVNHoverHandler : MonoBehaviour, IPointerEnterHandler, IPointerExitHandler
{
    [SerializeField]
    private string _tooltipText = string.Empty;

    private bool _isDestroyed;

    public string TooltipText
    {
        get => _tooltipText ?? string.Empty;
        set => _tooltipText = value ?? string.Empty;
    }

    public void SetTooltip(string tooltip)
    {
        _tooltipText = tooltip ?? string.Empty;
    }

    public void OnPointerEnter(PointerEventData eventData)
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return;

        if (!string.IsNullOrEmpty(_tooltipText))
        {
            try { SVNLogBridge.LogTooltip(_tooltipText); }
            catch { }
        }
    }

    public void OnPointerExit(PointerEventData eventData)
    {
        ClearTooltipSafe();
    }

    private void OnEnable()
    {
        _isDestroyed = false;
    }

    private void OnDisable()
    {
        ClearTooltipSafe();
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        _tooltipText = string.Empty;
        ClearTooltipSafe();
    }

    private static void ClearTooltipSafe()
    {
        if (SVNLogBridge.IsShuttingDown)
            return;

        try { SVNLogBridge.ClearTooltip(); }
        catch { }
    }
}
