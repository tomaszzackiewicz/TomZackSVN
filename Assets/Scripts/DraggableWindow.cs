using UnityEngine;
using UnityEngine.EventSystems;

namespace SVN.Core
{
    [RequireComponent(typeof(RectTransform))]
    public class DraggableWindow : MonoBehaviour, IBeginDragHandler, IDragHandler
    {
        private RectTransform _window;
        private Vector2 _offset;

        private void Awake()
        {
            _window = GetComponent<RectTransform>();
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData == null) return;

            RectTransform window = EnsureWindow();
            if (window == null || window.parent is not RectTransform parentRect)
                return;

            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    parentRect,
                    eventData.position,
                    eventData.pressEventCamera,
                    out Vector2 localPoint))
            {
                _offset = window.anchoredPosition - localPoint;
            }
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData == null) return;

            RectTransform window = EnsureWindow();
            if (window == null || window.parent is not RectTransform parentRect)
                return;

            Camera cam = eventData.pressEventCamera != null
                ? eventData.pressEventCamera
                : eventData.enterEventCamera;

            if (RectTransformUtility.ScreenPointToLocalPointInRectangle(
                    parentRect,
                    eventData.position,
                    cam,
                    out Vector2 localPoint))
            {
                window.anchoredPosition = localPoint + _offset;
            }
        }

        private RectTransform EnsureWindow()
        {
            if (_window == null)
                _window = GetComponent<RectTransform>();

            return _window;
        }
    }
}
