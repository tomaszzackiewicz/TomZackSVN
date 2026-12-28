using System.Collections;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    public class SmoothScroll : MonoBehaviour
    {
        [SerializeField] private ScrollRect scrollRect;
        [SerializeField] private float scrollSpeed = 20f;
        [SerializeField] private bool autoScroll = true;

        private float _targetPosition = -1f;
        private float _lastHeight = -1f;
        private Coroutine _ensureRoutine;
        private bool _isDestroyed;

        private void Awake()
        {
            _isDestroyed = false;
        }

        private void Start()
        {
            if (scrollRect == null)
            {
                enabled = false;
                return;
            }

            RectTransform content = scrollRect.content;
            _lastHeight = content != null ? content.rect.height : -1f;
        }

        private void OnEnable()
        {
            _isDestroyed = false;
            _targetPosition = -1f;

            if (scrollRect != null)
            {
                RectTransform content = scrollRect.content;
                _lastHeight = content != null ? content.rect.height : -1f;
            }
        }

        private void OnDisable()
        {
            StopEnsureRoutine();
            _targetPosition = -1f;
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            StopEnsureRoutine();
            scrollRect = null;
        }

        private void Update()
        {
            if (_isDestroyed || scrollRect == null || SVNLogBridge.IsShuttingDown)
                return;

            RectTransform content = scrollRect.content;
            if (autoScroll && content != null)
            {
                float currentHeight = content.rect.height;
                if (!Mathf.Approximately(currentHeight, _lastHeight) &&
                    !float.IsNaN(currentHeight) &&
                    !float.IsInfinity(currentHeight))
                {
                    _lastHeight = currentHeight;
                    ScrollToBottom();
                }
            }

            if (_targetPosition >= 0f)
            {
                float currentPos = scrollRect.verticalNormalizedPosition;
                float t = 1f - Mathf.Exp(-Mathf.Max(0.01f, scrollSpeed) * Time.unscaledDeltaTime);
                float nextPos = Mathf.Lerp(currentPos, _targetPosition, t);

                if (Mathf.Abs(nextPos - _targetPosition) < 0.001f)
                {
                    scrollRect.verticalNormalizedPosition = _targetPosition;
                    _targetPosition = -1f;
                }
                else
                {
                    scrollRect.verticalNormalizedPosition = nextPos;
                }
            }
        }

        public void ScrollToBottom()
        {
            if (_isDestroyed || scrollRect == null || !isActiveAndEnabled || !gameObject.activeInHierarchy)
                return;

            StopEnsureRoutine();
            _ensureRoutine = StartCoroutine(EnsureScroll());
        }

        public void CancelAutoScroll()
        {
            StopEnsureRoutine();
            _targetPosition = -1f;
        }

        private void StopEnsureRoutine()
        {
            if (_ensureRoutine == null) return;
            try { StopCoroutine(_ensureRoutine); } catch { }
            _ensureRoutine = null;
        }

        private IEnumerator EnsureScroll()
        {
            yield return new WaitForEndOfFrame();

            if (_isDestroyed || scrollRect == null || SVNLogBridge.IsShuttingDown)
            {
                _ensureRoutine = null;
                yield break;
            }

            Canvas.ForceUpdateCanvases();
            _targetPosition = 0f;

            yield return null;

            if (_isDestroyed || scrollRect == null || SVNLogBridge.IsShuttingDown)
            {
                _ensureRoutine = null;
                yield break;
            }

            _targetPosition = 0f;
            _ensureRoutine = null;
        }
    }
}
