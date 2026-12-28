using System;
using SVN.Core;
using UnityEngine;
using UnityEngine.EventSystems;

public sealed class SvnRightClickForwarder : MonoBehaviour, IPointerClickHandler
{
    private SvnLineController _owner;
    private bool _isDestroyed;

    public void Init(SvnLineController owner) => _owner = owner;

    private void OnEnable()
    {
        _isDestroyed = false;
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        _owner = null;
    }

    public void OnPointerClick(PointerEventData eventData)
    {
        if (_isDestroyed || !isActiveAndEnabled || SVNLogBridge.IsShuttingDown)
            return;

        if (eventData == null || eventData.dragging || eventData.button != PointerEventData.InputButton.Right)
            return;

        SvnLineController owner = _owner;
        if (owner == null || owner.Element == null || owner.Element.IsFolder)
            return;

        eventData.Use();

        try
        {
            owner.RequestSnapshotMenu(eventData.position);
        }
        catch (Exception ex)
        {
            try { SVNLogBridge.LogException(ex); }
            catch { }
        }
    }
}
