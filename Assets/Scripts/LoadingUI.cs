using System;
using System.Text;
using System.Threading;
using TMPro;
using UnityEngine;
using SVN.Core;

namespace SVN.UI
{
    public class LoadingUI : MonoBehaviour
    {
        [Header("References")]
        [SerializeField] private TextMeshProUGUI animatedDots;
        [SerializeField] private SVNManager svnManager;

        [Header("Wave Settings")]
        [SerializeField] private int dotCount = 50;
        [SerializeField] private float pulseSpeed = 5f;
        [SerializeField] private float waveTightness = 0.2f;
        [SerializeField] private float waveAmplitude = 0.3f;

        private readonly StringBuilder _sb = new StringBuilder(2048);
        private readonly string[] _hexCache = new string[256];

        private SVNManager _subscribedManager;
        private int _frameCounter;
        private int _isDestroyed;
        private bool _wasProcessing;
        private const int FramesBetweenUpdates = 3;

        private WindowsTaskbarProgress.TaskbarState? _lastTaskbarState;
        private WindowsTaskbarProgress.TaskbarState _pendingTaskbarState;
        private bool _pendingTaskbarFlash;
        private bool _taskbarUpdateQueued;

        private void Awake()
        {
            Volatile.Write(ref _isDestroyed, 0);

            for (int i = 0; i < 256; i++)
            {
                _hexCache[i] = i.ToString("X2");
            }
        }

        private void OnEnable()
        {
            if (Volatile.Read(ref _isDestroyed) == 1) return;
            SubscribeToManager(svnManager ?? SVNManager.Instance);
        }

        private void OnDisable()
        {
            UnsubscribeFromManager();

            if (animatedDots != null && !string.IsNullOrEmpty(animatedDots.text))
                animatedDots.text = string.Empty;

            if (_wasProcessing)
            {
                _wasProcessing = false;
                QueueTaskbarState(WindowsTaskbarProgress.TaskbarState.NoProgress, flash: false);
            }
        }

        private void OnDestroy()
        {
            Volatile.Write(ref _isDestroyed, 1);
            UnsubscribeFromManager();
        }

        private void SubscribeToManager(SVNManager manager)
        {
            if (ReferenceEquals(_subscribedManager, manager)) return;

            UnsubscribeFromManager();
            _subscribedManager = manager;

            if (_subscribedManager != null)
                _subscribedManager.OnProcessingStateChanged += HandleProcessingStateChanged;
        }

        private void UnsubscribeFromManager()
        {
            if (_subscribedManager == null) return;

            try { _subscribedManager.OnProcessingStateChanged -= HandleProcessingStateChanged; }
            catch { }

            _subscribedManager = null;
        }

        private void HandleProcessingStateChanged(bool isProcessing)
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;

            if (!isProcessing)
            {
                if (animatedDots != null && !string.IsNullOrEmpty(animatedDots.text))
                    animatedDots.text = string.Empty;

                bool flash = _wasProcessing;
                _wasProcessing = false;
                QueueTaskbarState(WindowsTaskbarProgress.TaskbarState.NoProgress, flash);
                return;
            }

            _wasProcessing = true;
            QueueTaskbarState(WindowsTaskbarProgress.TaskbarState.Indeterminate, flash: false);
        }

        // FIX: pierwsze SetState taskbara kosztuje okolo 11 ms (inicjalizacja COM).
        // Nie robimy go w handlerze zdarzenia, tylko w osobnej akcji dispatchera,
        // a powtorzenia tego samego stanu pomijamy calkowicie.
        private void QueueTaskbarState(WindowsTaskbarProgress.TaskbarState state, bool flash)
        {
            _pendingTaskbarState = state;
            _pendingTaskbarFlash |= flash;

            if (_taskbarUpdateQueued) return;
            _taskbarUpdateQueued = true;

            UnityMainThreadDispatcher.Enqueue(ApplyPendingTaskbarState);
        }

        private void ApplyPendingTaskbarState()
        {
            _taskbarUpdateQueued = false;
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;

            var state = _pendingTaskbarState;
            bool flash = _pendingTaskbarFlash;
            _pendingTaskbarFlash = false;

            if (_lastTaskbarState.HasValue && _lastTaskbarState.Value == state && !flash)
                return;

            SetTaskbarStateSafe(state);
            _lastTaskbarState = state;

            if (flash)
                FlashTaskbarSafe();
        }

        private void Update()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;

            SVNManager manager = _subscribedManager ?? svnManager ?? SVNManager.Instance;
            if (manager == null || !manager.IsProcessing || animatedDots == null) return;

            _frameCounter++;
            if (_frameCounter < FramesBetweenUpdates) return;
            _frameCounter = 0;

            int count = Mathf.Max(0, dotCount);
            if (count == 0)
            {
                if (!string.IsNullOrEmpty(animatedDots.text))
                    animatedDots.text = string.Empty;
                return;
            }

            _sb.Clear();
            _sb.Append("<nobr><size=150%>");

            float currentTime = Time.time;

            for (int i = 0; i < count; i++)
            {
                float offset = i * waveTightness;
                float angle = currentTime * pulseSpeed - offset;

                float sinVal = Mathf.Sin(angle);
                float vOffset = sinVal * waveAmplitude;

                float alphaFactor = (sinVal + 1f) * 0.5f;
                alphaFactor *= alphaFactor;

                int alphaInt = Mathf.Clamp(Mathf.RoundToInt(alphaFactor * 255f), 0, 255);
                string alphaHex = _hexCache[alphaInt];

                _sb.Append("<voffset=");
                AppendFixed2(_sb, vOffset);
                _sb.Append("em><alpha=#").Append(alphaHex).Append(">.</voffset>");
            }

            _sb.Append("</size></nobr>");
            animatedDots.text = _sb.ToString();
        }

        private static void AppendFixed2(StringBuilder sb, float value)
        {
            if (value < 0f)
            {
                sb.Append('-');
                value = -value;
            }

            int scaled = Mathf.RoundToInt(value * 100f);
            int whole = scaled / 100;
            int frac = scaled % 100;

            sb.Append(whole).Append('.');
            if (frac < 10) sb.Append('0');
            sb.Append(frac);
        }

        private static void SetTaskbarStateSafe(WindowsTaskbarProgress.TaskbarState state)
        {
            try { WindowsTaskbarProgress.SetState(state); }
            catch { }
        }

        private static void FlashTaskbarSafe()
        {
            try { WindowsTaskbarProgress.Flash(); }
            catch { }
        }
    }
}