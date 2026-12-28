using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace SVN.Core
{
    [RequireComponent(typeof(LayoutElement))]
    public class RepoTreeItemSizer : MonoBehaviour
    {
        [SerializeField] private RectTransform childrenContainer;
        [SerializeField] private float rowHeight = 25f;

        private LayoutElement _layoutElement;
        private bool _isDestroyed;

        private static readonly List<RepoTreeItemSizer> _dirtyQueue = new List<RepoTreeItemSizer>(64);
        private static readonly List<RepoTreeItemSizer> _flushBuffer = new List<RepoTreeItemSizer>(64);
        private static bool _flushScheduled;
        private static bool _quitHookRegistered;

        public RectTransform ChildrenContainer
        {
            get => childrenContainer;
            set => childrenContainer = value;
        }

        public float RowHeight
        {
            get => rowHeight;
            set => rowHeight = Mathf.Max(0f, value);
        }

        private void Awake()
        {
            _isDestroyed = false;
            _layoutElement = GetComponent<LayoutElement>();
            EnsureQuitHook();
        }

        private void OnEnable()
        {
            _isDestroyed = false;
            EnsureQuitHook();
        }

        private void OnDisable()
        {
            _dirtyQueue.Remove(this);
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            _dirtyQueue.Remove(this);
            _layoutElement = null;
            childrenContainer = null;
        }

        /// <summary>
        /// Natychmiastowe przeliczenie (zachowanie wsteczne). Jeśli wołasz to
        /// z pętli po wielu węzłach — użyj MarkDirty() zamiast tego.
        /// </summary>
        public void UpdateHeight()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;

            if (_layoutElement == null)
                _layoutElement = GetComponent<LayoutElement>();

            if (_layoutElement == null || childrenContainer == null) return;

            float targetHeight = Mathf.Max(0f, rowHeight);

            if (childrenContainer.gameObject.activeInHierarchy)
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(childrenContainer);
                float childHeight = childrenContainer.rect.height;
                if (childHeight > 0f && !float.IsNaN(childHeight) && !float.IsInfinity(childHeight))
                    targetHeight += childHeight;
            }

            if (!Mathf.Approximately(_layoutElement.preferredHeight, targetHeight))
                _layoutElement.preferredHeight = targetHeight;
        }

        /// <summary>
        /// Wersja batched. Wołaj zamiast UpdateHeight(), gdy zmieniasz wiele
        /// węzłów w jednej klatce. Flush odpala się raz na Canvas.willRenderCanvases.
        /// </summary>
        public void MarkDirty()
        {
            if (_isDestroyed || SVNLogBridge.IsShuttingDown) return;
            if (!isActiveAndEnabled) return;

            EnsureQuitHook();

            for (int i = 0; i < _dirtyQueue.Count; i++)
            {
                if (ReferenceEquals(_dirtyQueue[i], this))
                    return;
            }

            _dirtyQueue.Add(this);

            if (_flushScheduled) return;
            _flushScheduled = true;

            Canvas.willRenderCanvases += FlushDirty;
        }

        private static void FlushDirty()
        {
            Canvas.willRenderCanvases -= FlushDirty;
            _flushScheduled = false;

            if (_dirtyQueue.Count == 0) return;

            _flushBuffer.Clear();
            for (int i = 0; i < _dirtyQueue.Count; i++)
            {
                RepoTreeItemSizer item = _dirtyQueue[i];
                if (item != null && !item._isDestroyed)
                    _flushBuffer.Add(item);
            }
            _dirtyQueue.Clear();

            // Najpierw głębsze węzły (większy Depth / głębokość w hierarchii),
            // żeby rodzice czytali już przeliczone wysokości dzieci.
            _flushBuffer.Sort((a, b) => GetHierarchyDepth(b).CompareTo(GetHierarchyDepth(a)));

            for (int i = 0; i < _flushBuffer.Count; i++)
            {
                RepoTreeItemSizer sizer = _flushBuffer[i];
                if (sizer == null || sizer._isDestroyed || !sizer.isActiveAndEnabled)
                    continue;

                sizer.UpdateHeight();
            }

            _flushBuffer.Clear();
        }

        private static int GetHierarchyDepth(RepoTreeItemSizer sizer)
        {
            int depth = 0;
            Transform current = sizer.transform;
            while (current != null && current.parent != null)
            {
                depth++;
                current = current.parent;
            }
            return depth;
        }

        private static void EnsureQuitHook()
        {
            if (_quitHookRegistered) return;
            _quitHookRegistered = true;
            Application.quitting += HandleApplicationQuitting;
        }

        private static void HandleApplicationQuitting()
        {
            Canvas.willRenderCanvases -= FlushDirty;
            _flushScheduled = false;
            _dirtyQueue.Clear();
            _flushBuffer.Clear();
        }
    }
}
