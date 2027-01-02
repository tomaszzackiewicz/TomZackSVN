using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using SVN.Core;

public class ProtectedRowController : MonoBehaviour
{
    public event Action ActionCompleted;

    [Header("Etykiety przycisku-toggle (edytowalne)")]
    [SerializeField] private string lockLabelText = "Lock";
    [SerializeField] private string unlockLabelText = "Unlock";
    [SerializeField] private string lockedLabelText = "Locked";

    [Header("Teksty")]
    [SerializeField] private TMP_Text pathLabel = null;
    [SerializeField] private TMP_Text stateLabel = null;
    [SerializeField] private TMP_Text lockOwnerLabel = null;

    [Header("Przyciski")]
    [SerializeField] private Button lockButton = null;
    [SerializeField] private Button unprotectButton = null;
    [SerializeField] private Button revertButton = null;
    [SerializeField] private Button explorerButton = null;

    [Header("Etykiety przycisków (opcjonalne, jeśli nie dzieci)")]
    [SerializeField] private TMP_Text lockButtonLabel = null;
    [SerializeField] private TMP_Text unprotectButtonLabel = null;
    [SerializeField] private TMP_Text revertButtonLabel = null;

    [Header("Wyróżnienie wiersza")]
    [SerializeField] private Image rowBackground = null;
    [SerializeField] private Color baseColor = new Color(1f, 1f, 1f, 0.05f);
    [SerializeField] private Color lockedColor = new Color(1f, 0.55f, 0.15f, 0.18f);

    private SVNFileProtection.ProtectionInfo _info;
    private Func<string, string, Task> _unlockAction;
    private Func<string, string, Task> _lockAction;
    private Func<string, string, Task> _unprotectAction;
    private Func<string, string, Task> _revertAction;
    private TMP_Text _logArea;

    private Dictionary<Button, SVNHoverHandler> _hoverCache;

    private UnityAction _onLockClick;
    private UnityAction _onUnprotectClick;
    private UnityAction _onRevertClick;
    private UnityAction _onExplorerClick;

    private bool _buttonsWired;
    private int _actionInFlight;

    // FIX: etykiety przyciskow rozwiazywane raz, nie GetComponentInChildren
    // przy kazdym Render.
    private TMP_Text _resolvedLockButtonLabel;
    private TMP_Text _resolvedUnprotectButtonLabel;
    private TMP_Text _resolvedRevertButtonLabel;
    private bool _buttonLabelsResolved;
    private bool _isDestroyed;

    private void Awake()
    {
        EnsureHandlers();
        ResolveButtonLabels();

        _hoverCache = new Dictionary<Button, SVNHoverHandler>();
        foreach (var btn in GetComponentsInChildren<Button>(true))
        {
            if (btn == null) continue;
            var hover = btn.GetComponent<SVNHoverHandler>();
            if (hover == null) hover = btn.gameObject.AddComponent<SVNHoverHandler>();
            _hoverCache[btn] = hover;
        }
    }

    private void ResolveButtonLabels()
    {
        if (_buttonLabelsResolved) return;
        _resolvedLockButtonLabel = lockButtonLabel != null
            ? lockButtonLabel
            : lockButton?.GetComponentInChildren<TMP_Text>(true);
        _resolvedUnprotectButtonLabel = unprotectButtonLabel != null
            ? unprotectButtonLabel
            : unprotectButton?.GetComponentInChildren<TMP_Text>(true);
        _resolvedRevertButtonLabel = revertButtonLabel != null
            ? revertButtonLabel
            : revertButton?.GetComponentInChildren<TMP_Text>(true);
        _buttonLabelsResolved = true;
    }

    private void EnsureHandlers()
    {
        _onLockClick ??= OnLockClick;
        _onUnprotectClick ??= OnUnprotectClick;
        _onRevertClick ??= OnRevertClick;
        _onExplorerClick ??= OnExplorerClick;
    }

    private void OnDestroy()
    {
        _isDestroyed = true;
        RemoveListeners();
        ActionCompleted = null;
    }

    private void WireButtons()
    {
        EnsureHandlers();
        if (_buttonsWired) return;

        if (lockButton != null) lockButton.onClick.AddListener(_onLockClick);
        if (unprotectButton != null) unprotectButton.onClick.AddListener(_onUnprotectClick);
        if (revertButton != null) revertButton.onClick.AddListener(_onRevertClick);
        if (explorerButton != null) explorerButton.onClick.AddListener(_onExplorerClick);

        _buttonsWired = true;
    }

    private void RemoveListeners()
    {
        EnsureHandlers();

        if (lockButton != null && _onLockClick != null)
            lockButton.onClick.RemoveListener(_onLockClick);

        if (unprotectButton != null && _onUnprotectClick != null)
            unprotectButton.onClick.RemoveListener(_onUnprotectClick);

        if (revertButton != null && _onRevertClick != null)
            revertButton.onClick.RemoveListener(_onRevertClick);

        if (explorerButton != null && _onExplorerClick != null)
            explorerButton.onClick.RemoveListener(_onExplorerClick);

        _buttonsWired = false;
    }

    public void Setup(
        SVNFileProtection.ProtectionInfo info,
        Func<string, string, Task> unlockAction,
        Func<string, string, Task> lockAction,
        Func<string, string, Task> unprotectAction,
        Func<string, string, Task> revertAction,
        TMP_Text logArea)
    {
        if (!IsAlive()) return;
        EnsureHandlers();

        _info = info;
        _unlockAction = unlockAction;
        _lockAction = lockAction;
        _unprotectAction = unprotectAction;
        _revertAction = revertAction;
        _logArea = logArea;

        WireButtons();

        try
        {
            Render();
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogError($"[ProtectedRow] Setup failed for '{info?.Path}': {ex}");
        }
    }

    public void UpdateInfo(SVNFileProtection.ProtectionInfo info)
    {
        if (!IsAlive()) return;
        _info = info;
        Render();
    }

    private void Render()
    {
        if (_info == null || !IsAlive()) return;

        bool protectedFile = _info.State == SVNFileProtection.ProtectionState.Protected;
        bool pendingAdd = _info.State == SVNFileProtection.ProtectionState.PendingAdd;
        bool pendingRem = _info.State == SVNFileProtection.ProtectionState.PendingRemoval;
        bool hasLock = !string.IsNullOrWhiteSpace(_info.LockOwner);

        if (stateLabel != null)
        {
            if (protectedFile && _info.LockIsMine)
                stateLabel.text = "<color=#66FF66><b>[EDITABLE]</b></color>";
            else if (protectedFile && hasLock)
                stateLabel.text = "<color=#991B1B><b>[FOREIGN]</b></color>";
            else if (protectedFile)
                stateLabel.text = "<color=#FFA500><b>[READ-ONLY]</b></color>";
            else if (pendingAdd)
                stateLabel.text = "<color=#4FC3F7><b>[PENDING+]</b></color>";
            else
                stateLabel.text = "<color=#FFA500><b>[PENDING-]</b></color>";
        }

        if (pathLabel != null) pathLabel.text = EscapeForTMP(_info.Path);

        if (lockOwnerLabel != null)
        {
            if (_info.LockIsMine) lockOwnerLabel.text = "lock: you";
            else if (hasLock) lockOwnerLabel.text = $"lock: {EscapeForTMP(_info.LockOwner)}";
            else if (protectedFile) lockOwnerLabel.text = "no lock — read-only for everyone";
            else if (pendingAdd) lockOwnerLabel.text = "protection not published yet";
            else lockOwnerLabel.text = "removal not committed yet";
        }

        string safeOwner = EscapeForTMP(_info.LockOwner);

        ResolveButtonLabels();
        var lockText = _resolvedLockButtonLabel;
        if (lockButton != null)
        {
            if (!protectedFile)
            {
                lockButton.gameObject.SetActive(false);
            }
            else if (_info.LockIsMine)
            {
                lockButton.gameObject.SetActive(true);
                lockButton.interactable = true;
                if (lockText != null) lockText.text = unlockLabelText;
                BindHover(lockButton, "Release your lock.");
            }
            else if (hasLock)
            {
                lockButton.gameObject.SetActive(true);
                lockButton.interactable = false;
                if (lockText != null) lockText.text = lockedLabelText;
                BindHover(lockButton, $"Locked by {safeOwner}. Steal in LOCKS panel.");
            }
            else
            {
                lockButton.gameObject.SetActive(true);
                lockButton.interactable = true;
                if (lockText != null) lockText.text = lockLabelText;
                BindHover(lockButton, "Take the lock — file becomes editable.");
            }
        }

        var unprotectText = _resolvedUnprotectButtonLabel;
        if (unprotectButton != null)
        {
            bool foreignLock = hasLock && !_info.LockIsMine;

            unprotectButton.gameObject.SetActive(true);
            unprotectButton.interactable = !foreignLock;

            string blockedNote = foreignLock
                ? $" [BLOCKED: locked by {safeOwner} — steal first]"
                : "";

            if (pendingAdd)
            {
                if (unprotectText != null) unprotectText.text = "Publish";
                BindHover(unprotectButton, "Commit protection (retry)." + blockedNote);
            }
            else if (pendingRem)
            {
                if (unprotectText != null) unprotectText.text = "Finish";
                BindHover(unprotectButton, "Commit removal (retry)." + blockedNote);
            }
            else
            {
                if (unprotectText != null) unprotectText.text = "Unprotect";
                BindHover(unprotectButton, "Remove svn:needs-lock." + blockedNote);
            }
        }

        var revertText = _resolvedRevertButtonLabel;
        if (revertButton != null)
        {
            bool revertActive = pendingAdd || pendingRem;

            revertButton.gameObject.SetActive(true);
            revertButton.interactable = revertActive;

            if (revertText != null)
                revertText.text = pendingRem ? "Restore" : "Cancel";

            BindHover(revertButton, revertActive
                ? (pendingRem ? "Restore protection from BASE." : "Cancel unpublished protection.")
                : "Nothing to cancel.");
        }

        if (explorerButton != null)
            BindHover(explorerButton, "Open in Explorer.");

        if (rowBackground != null)
            rowBackground.color = hasLock ? lockedColor : baseColor;

        // Rebuild w trakcie akcji nie moze odblokowac przyciskow.
        if (Volatile.Read(ref _actionInFlight) == 1)
            DisableActionButtons();
    }

    private bool TryEnterAction() => Interlocked.CompareExchange(ref _actionInFlight, 1, 0) == 0;
    private void ExitAction() => Interlocked.Exchange(ref _actionInFlight, 0);

    private void DisableActionButtons()
    {
        if (!IsAlive()) return;
        if (lockButton != null) lockButton.interactable = false;
        if (unprotectButton != null) unprotectButton.interactable = false;
        if (revertButton != null) revertButton.interactable = false;
    }

    private async void OnLockClick()
    {
        if (_info == null || !IsAlive() || !TryEnterAction()) return;
        DisableActionButtons();

        try
        {
            if (_info.LockIsMine)
            {
                if (_unlockAction != null) await _unlockAction(_info.Path, _info.LockOwner);
            }
            else
            {
                if (_lockAction != null) await _lockAction(_info.Path, _info.LockOwner);
            }
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogError($"[ProtectedRow] Lock action failed for '{_info?.Path}': {ex}");
        }
        finally
        {
            ExitAction();
            if (IsAlive())
            {
                // FIX: przyciski wracaja takze po nieudanej akcji, bez
                // czekania na rebuild z panelu.
                Render();
                ActionCompleted?.Invoke();
            }
        }
    }

    private async void OnUnprotectClick()
    {
        if (_info == null || !IsAlive() || !TryEnterAction()) return;
        DisableActionButtons();

        try
        {
            if (_unprotectAction != null) await _unprotectAction(_info.Path, _info.LockOwner);
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogError($"[ProtectedRow] Unprotect action failed for '{_info?.Path}': {ex}");
        }
        finally
        {
            ExitAction();
            if (IsAlive())
            {
                // FIX: przyciski wracaja takze po nieudanej akcji, bez
                // czekania na rebuild z panelu.
                Render();
                ActionCompleted?.Invoke();
            }
        }
    }

    private async void OnRevertClick()
    {
        if (_info == null || !IsAlive() || !TryEnterAction()) return;
        DisableActionButtons();

        try
        {
            if (_revertAction != null) await _revertAction(_info.Path, _info.LockOwner);
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogError($"[ProtectedRow] Revert action failed for '{_info?.Path}': {ex}");
        }
        finally
        {
            ExitAction();
            if (IsAlive())
            {
                // FIX: przyciski wracaja takze po nieudanej akcji, bez
                // czekania na rebuild z panelu.
                Render();
                ActionCompleted?.Invoke();
            }
        }
    }

    private void OnExplorerClick()
    {
        if (_info == null || string.IsNullOrWhiteSpace(_info.Path) || !IsAlive()) return;

        try
        {
            string abs = MakeAbsolutePath(_info.Path).Replace('/', (char)92);

            if (File.Exists(abs))
            {
                StartExplorer($"/select,\"{abs}\"");
                return;
            }

            string dir = Path.GetDirectoryName(abs);

            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                StartExplorer($"\"{dir}\"");
                LogToPanel($"Explorer: file missing locally — opened parent: {EscapeForTMP(_info.Path)}");
                return;
            }

            LogToPanel($"Explorer: path not found: {EscapeForTMP(_info.Path)}");
        }
        catch (Exception ex)
        {
            LogToPanel($"Explorer failed: {EscapeForTMP(ex.Message)}");
        }
    }

    private static void StartExplorer(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = args,
            UseShellExecute = true,
            ErrorDialog = false
        };
        using var proc = Process.Start(psi);
    }

    private static string MakeAbsolutePath(string path)
    {
        string p = (path ?? "").Replace((char)92, '/').Trim();
        if (Path.IsPathRooted(p) || p.StartsWith("//", StringComparison.Ordinal)) return p;

        string root = (SVNManager.Instance?.WorkingDir ?? "").Replace((char)92, '/').Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(root)) return p;
        return root + "/" + p.TrimStart('/');
    }

    private void BindHover(Button btn, string tooltip)
    {
        if (btn != null && _hoverCache != null && _hoverCache.TryGetValue(btn, out var handler))
            handler.TooltipText = tooltip;
    }

    private void LogToPanel(string message)
    {
        if (!IsAlive()) return;
        if (_logArea is TextMeshProUGUI ugui)
            SVNLogBridge.UpdateUIField(ugui, message, append: true);
        else
            SVNLogBridge.LogLine(message, true);
    }

    private bool IsAlive() => this != null && !_isDestroyed && !SVNLogBridge.IsShuttingDown;

    private static string EscapeForTMP(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        if (s.IndexOf('<') < 0 && s.IndexOf('>') < 0) return s;
        return s.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
    }
}
