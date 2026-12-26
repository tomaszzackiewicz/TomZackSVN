using UnityEngine;
using UnityEngine.EventSystems;

public sealed class SvnRightClickForwarder : MonoBehaviour, IPointerClickHandler
{
    private SvnLineController _owner;

    public void Init(SvnLineController owner) => _owner = owner;

    public void OnPointerClick(PointerEventData eventData)
    {
        if (eventData == null || eventData.button != PointerEventData.InputButton.Right)
            return;

        if (_owner == null || _owner.Element == null || _owner.Element.IsFolder)
            return;

        eventData.Use();
        _owner.RequestSnapshotMenu(eventData.position);
    }
}
