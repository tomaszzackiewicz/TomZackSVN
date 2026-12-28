using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using SVN.Core;

namespace SVN.Core
{
    public class EditMessagePopup : MonoBehaviour
    {
        public static EditMessagePopup Instance { get; private set; }

        [SerializeField] private TMP_InputField inputField;
        [SerializeField] private TextMeshProUGUI titleText;

        private long currentRevision;
        private SVNManager currentManager;
        private Action<string> onSuccess;

        private int _saveInProgress;
        private int _isDestroyed;
        private CancellationTokenSource _saveCts;
        private UnityAction<string> _onSubmitHandler;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;
            Volatile.Write(ref _isDestroyed, 0);
            gameObject.SetActive(false);
        }

        private void Start()
        {
            if (inputField == null) return;

            _onSubmitHandler = _ => SaveAndClose();
            inputField.onSubmit.RemoveListener(_onSubmitHandler);
            inputField.onSubmit.AddListener(_onSubmitHandler);
        }

        private void OnDestroy()
        {
            Volatile.Write(ref _isDestroyed, 1);

            if (Instance == this)
                Instance = null;

            if (inputField != null && _onSubmitHandler != null)
                inputField.onSubmit.RemoveListener(_onSubmitHandler);

            ScheduleCancelAndDispose(Interlocked.Exchange(ref _saveCts, null));
        }

        public static void Show(long revision, string currentMessage, SVNManager manager, Action<string> onEdited)
        {
            if (Instance == null || Volatile.Read(ref Instance._isDestroyed) == 1 || SVNLogBridge.IsShuttingDown)
            {
                LogErrorSafe("EditMessagePopup not in scene!");
                return;
            }

            Instance.currentRevision = revision;
            Instance.currentManager = manager;
            Instance.onSuccess = onEdited;

            if (Instance.inputField != null)
                Instance.inputField.SetTextWithoutNotify(currentMessage ?? string.Empty);

            if (Instance.titleText != null)
                Instance.titleText.text = $"Edit message for r{revision} and press Enter";

            Instance.gameObject.SetActive(true);

            if (Instance.inputField != null)
            {
                Instance.inputField.Select();
                Instance.inputField.ActivateInputField();
            }
        }

        private async void SaveAndClose()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            if (Interlocked.Exchange(ref _saveInProgress, 1) == 1) return;

            var localCts = new CancellationTokenSource();
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _saveCts, localCts));
            CancellationToken token = localCts.Token;

            bool succeeded = false;
            string newMessage = null;
            Action<string> callbackToFire = null;

            try
            {
                if (currentManager == null || string.IsNullOrWhiteSpace(currentManager.WorkingDir))
                {
                    LogErrorSafe("[EditMessagePopup] Manager or working directory not set — cannot save.");
                    return;
                }

                newMessage = inputField != null ? inputField.text.Trim() : string.Empty;
                if (string.IsNullOrEmpty(newMessage)) return;

                for (int i = 0; i < newMessage.Length; i++)
                {
                    char c = newMessage[i];
                    if (char.IsControl(c) && c != '\t')
                    {
                        LogErrorSafe("Message contains illegal control characters.");
                        return;
                    }
                }

                string repoUrl = await SvnRunner.GetRepoUrlAsync(currentManager.WorkingDir, token).ConfigureAwait(true);
                token.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(repoUrl))
                {
                    LogErrorSafe("[EditMessagePopup] Could not resolve repository URL.");
                    return;
                }

                string msgFile = Path.Combine(Path.GetTempPath(), $"svn_propmsg_{Guid.NewGuid():N}.txt");
                try
                {
                    await File.WriteAllTextAsync(msgFile, newMessage, new UTF8Encoding(false), token).ConfigureAwait(true);
                    token.ThrowIfCancellationRequested();

                    string args = $"propset --revprop -r {currentRevision} svn:log -F \"{msgFile}\" \"{repoUrl}\"";
                    await SvnRunner.RunAsync(args, currentManager.WorkingDir, true, token).ConfigureAwait(true);
                }
                finally
                {
                    try { if (File.Exists(msgFile)) File.Delete(msgFile); } catch { }
                }

                succeeded = true;
                callbackToFire = onSuccess;
            }
            catch (OperationCanceledException)
            {
                // Zamknięto lub anulowano popup w trakcie — cicho.
            }
            catch (Exception ex)
            {
                string msg = ex.Message ?? string.Empty;
                if (msg.Contains("E175008") || msg.Contains("pre-revprop-change", StringComparison.OrdinalIgnoreCase))
                    LogErrorSafe("Server does not allow editing revision properties (pre-revprop-change hook). Ask your SVN admin.");
                else
                    LogErrorSafe("Failed to edit log: " + msg);
            }
            finally
            {
                Interlocked.CompareExchange(ref _saveCts, null, localCts);
                ScheduleCancelAndDispose(localCts);
                Volatile.Write(ref _saveInProgress, 0);
            }

            if (!succeeded || Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown)
                return;

            try
            {
                callbackToFire?.Invoke(newMessage);
            }
            catch (Exception cbEx)
            {
                LogErrorSafe($"[EditMessagePopup] onSuccess threw: {cbEx.Message}");
            }

            CloseInternal();
        }

        public void Cancel()
        {
            ScheduleCancelAndDispose(Interlocked.Exchange(ref _saveCts, null));
            onSuccess = null;
            CloseInternal();
        }

        private void CloseInternal()
        {
            if (this != null)
                gameObject.SetActive(false);
        }

        private static void ScheduleCancelAndDispose(CancellationTokenSource cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            _ = Task.Delay(1000).ContinueWith(_ =>
            {
                try { cts.Dispose(); } catch { }
            }, TaskScheduler.Default);
        }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogError(message); } catch { }
        }
    }
}
