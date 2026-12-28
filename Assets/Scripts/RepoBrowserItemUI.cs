using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace SVN.Core
{
    public class RepoBrowserItemUI : MonoBehaviour
    {
        [Header("UI References")]
        public TextMeshProUGUI indentText;
        public TextMeshProUGUI nameText;
        public Button foldButton;
        public TextMeshProUGUI foldArrowText;

        [Header("Action Buttons")]
        public Button logBtn;
        public Button blameBtn;
        public Button exportBtn;
        public Button copyPathBtn;

        [Header("Repo Browser Actions")]
        public Button checkoutFolderBtn;
        public Button copyRelPathBtn;

        private RepoNode _node;
        private SVNRepoBrowser _browser;
        private int _isDestroyed;

        private static readonly Color DirNameColor = new(0f, 0.2f, 0.4f);
        private static readonly Color FileNameColor = new(0.7f, 0.85f, 1f);

        private static readonly Dictionary<int, string> IndentCache = new();
        private static readonly object IndentCacheLock = new();

        private UnityAction _onCopyUrlClick;
        private UnityAction _onCopyRelPathClick;
        private UnityAction _onLogClick;
        private UnityAction _onExportClick;
        private UnityAction _onBlameClick;
        private UnityAction _onCheckoutFolderClick;
        private UnityAction _onFoldClick;

        public RepoNode Node => _node;

        private void Awake()
        {
            Volatile.Write(ref _isDestroyed, 0);

            _onCopyUrlClick = CopyUrlToClipboard;
            _onCopyRelPathClick = CopyRelativePath;
            _onLogClick = ShowLog;
            _onExportClick = OnExportClick;
            _onBlameClick = ShowBlame;
            _onCheckoutFolderClick = CheckoutFolderAction;
            _onFoldClick = OnFoldClick;

            if (foldArrowText != null)
            {
                foldArrowText.text = "▼";
                foldArrowText.rectTransform.localEulerAngles = new Vector3(0f, 0f, 90f);
            }
        }

        private void OnDisable()
        {
            RemoveAllListenersSafe();
        }

        private void OnDestroy()
        {
            Volatile.Write(ref _isDestroyed, 1);
            RemoveAllListenersSafe();
            _node = null;
            _browser = null;
        }

        private void RemoveAllListenersSafe()
        {
            if (foldButton != null && _onFoldClick != null)
                foldButton.onClick.RemoveListener(_onFoldClick);

            RemoveButtonListener(copyPathBtn, _onCopyUrlClick);
            RemoveButtonListener(copyRelPathBtn, _onCopyRelPathClick);
            RemoveButtonListener(logBtn, _onLogClick);
            RemoveButtonListener(exportBtn, _onExportClick);
            RemoveButtonListener(checkoutFolderBtn, _onCheckoutFolderClick);
            RemoveButtonListener(blameBtn, _onBlameClick);
        }

        private static void RemoveButtonListener(Button btn, UnityAction action)
        {
            if (btn == null || action == null) return;
            try { btn.onClick.RemoveListener(action); }
            catch { }
        }

        private bool HasTriangleGlyph()
        {
            var font = foldArrowText != null ? foldArrowText.font : null;
            return font != null && font.HasCharacter('▼');
        }

        /// <summary>
        /// isFiltering = true → ukrywamy fold button (płaska lista wyników)
        /// </summary>
        public void Initialize(RepoNode node, SVNRepoBrowser browser, bool isFiltering = false)
        {
            if (Volatile.Read(ref _isDestroyed) == 1) return;

            _node = node;
            _browser = browser;

            RenderIndent();
            RenderName();
            SetupFoldButton(isFiltering);
            SetupActionButtons();

            // Od razu ustawiamy poprawny stan strzałki (bez migania)
            if (node != null && node.IsDirectory && !isFiltering)
                UpdateArrowVisual(node.IsExpanded);
        }

        private void RenderIndent()
        {
            if (indentText == null || _node == null) return;

            int depth = Math.Max(0, _node.Depth);
            float targetWidth = depth <= 0 ? 0f : depth * 30f;
            indentText.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, targetWidth);

            if (depth <= 0)
            {
                indentText.text = string.Empty;
                return;
            }

            string cachedIndent;
            lock (IndentCacheLock)
            {
                if (!IndentCache.TryGetValue(depth, out cachedIndent))
                {
                    var sb = new StringBuilder(depth * 4);
                    for (int i = 0; i < depth; i++)
                        sb.Append(i == depth - 1 ? "└─ " : " |  ");

                    cachedIndent = sb.ToString();
                    IndentCache[depth] = cachedIndent;
                }
            }

            indentText.text = cachedIndent;
        }

        private void RenderName()
        {
            if (nameText == null || _node == null) return;

            string safeName = SanitizeRichText(_node.Name);
            string metaData = string.Empty;
            if (!string.IsNullOrEmpty(_node.LastChangedRev))
            {
                string safeAuthor = SanitizeRichText(_node.LastChangedAuthor);
                metaData = $"  <color=#BBBBBB><size=12>[ r{_node.LastChangedRev} - {safeAuthor} ]</size></color>";
            }

            string displayName = safeName + (_node.IsDirectory ? "/" : string.Empty);
            nameText.text = displayName + metaData;

            nameText.color = _node.IsDirectory ? DirNameColor : FileNameColor;
            nameText.fontStyle = _node.IsDirectory ? FontStyles.Bold : FontStyles.Normal;
        }

        private void SetupFoldButton(bool isFiltering)
        {
            if (foldButton == null) return;

            // Przy filtrze albo gdy to nie folder → ukryj przycisk
            if (_node == null || !_node.IsDirectory || isFiltering)
            {
                foldButton.gameObject.SetActive(false);
                return;
            }

            foldButton.gameObject.SetActive(true);
            foldButton.onClick.RemoveListener(_onFoldClick);
            foldButton.onClick.AddListener(_onFoldClick);
        }

        private void OnFoldClick()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            _browser?.ToggleNode(_node);
        }

        private void SetupActionButtons()
        {
            SetButtonActive(logBtn, false);
            SetButtonActive(blameBtn, false);
            SetButtonActive(exportBtn, false);
            SetButtonActive(copyPathBtn, false);
            SetButtonActive(checkoutFolderBtn, false);
            SetButtonActive(copyRelPathBtn, false);

            if (copyPathBtn != null) ActivateButton(copyPathBtn, _onCopyUrlClick, "Copy full URL.");
            if (copyRelPathBtn != null) ActivateButton(copyRelPathBtn, _onCopyRelPathClick, "Copy relative path (without server URL).");
            if (logBtn != null) ActivateButton(logBtn, _onLogClick, "View Log.");
            if (exportBtn != null) ActivateButton(exportBtn, _onExportClick, "Export file or folder to disk.");

            if (_node != null && _node.IsDirectory)
            {
                if (checkoutFolderBtn != null)
                    ActivateButton(checkoutFolderBtn, _onCheckoutFolderClick, "Checkout this specific folder to disk.");
            }
            else
            {
                if (blameBtn != null)
                    ActivateButton(blameBtn, _onBlameClick, "Blame.");
            }
        }

        private void CopyRelativePath()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            _browser?.CopyRelativePath(_node);
        }

        private void CheckoutFolderAction()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            _browser?.CheckoutFolder(_node);
        }

        private void ShowLog()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            SVNManager.Instance?.GetModule<SVNLog>()?.ShowLogForPath(_node?.FullUrl);
        }

        private void ShowBlame()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            SVNManager.Instance?.GetModule<SVNBlame>()?.ShowBlameInMainConsole(_node?.FullUrl);
        }

        private void CopyUrlToClipboard()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || _node == null) return;
            GUIUtility.systemCopyBuffer = _node.FullUrl ?? string.Empty;
        }

        private void OnExportClick()
        {
            if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;
            SafeFireAndForget(ExportItemAsync);
        }

        private async Task ExportItemAsync()
        {
            RepoNode targetNode = _node;
            if (targetNode == null || string.IsNullOrWhiteSpace(targetNode.FullUrl)) return;

            try
            {
                string workingDir = SVNManager.Instance?.WorkingDir;
                if (string.IsNullOrWhiteSpace(workingDir))
                {
                    LogErrorSafe("[RepoBrowser] No working directory — load a project first.");
                    return;
                }

                string cacheFolder = Path.Combine(SVNPrefs.TemporaryCachePath, "SVN_Exports");
                Directory.CreateDirectory(cacheFolder);

                string rawName = targetNode.Name ?? "export";
                string safeName = rawName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    ? Guid.NewGuid().ToString("N").Substring(0, 8)
                    : rawName;

                string tempPath = Path.Combine(
                    cacheFolder,
                    $"{safeName}_{DateTime.Now:HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 4)}");

                string command = $"export \"{targetNode.FullUrl}\" \"{tempPath}\" --force";

                LogLineSafe($"<color=yellow>[RepoBrowser]</color> Exporting {safeName}...");

                await SvnRunner.RunAsync(command, workingDir).ConfigureAwait(true);

                if (Volatile.Read(ref _isDestroyed) == 1 || SVNLogBridge.IsShuttingDown) return;

                if (Directory.Exists(tempPath) || File.Exists(tempPath))
                {
                    SVNManager.Instance?.GetModule<SVNExternal>()?.OpenInExplorerAndSelect(tempPath);
                    LogLineSafe($"<color=green>[RepoBrowser]</color> Exported successfully to: {tempPath}");
                }
                else
                {
                    LogErrorSafe("Failed to export item.");
                }

                _ = Task.Run(() => CleanupOldExports(cacheFolder));
            }
            catch (Exception ex)
            {
                LogErrorSafe($"Export failed: {ex.Message}");
            }
        }

        private static void CleanupOldExports(string cacheFolder)
        {
            try
            {
                if (!Directory.Exists(cacheFolder)) return;
                DateTime cutoff = DateTime.UtcNow.AddHours(-24);

                foreach (string entry in Directory.GetFileSystemEntries(cacheFolder))
                {
                    try
                    {
                        DateTime writeTime = Directory.Exists(entry)
                            ? Directory.GetLastWriteTimeUtc(entry)
                            : File.GetLastWriteTimeUtc(entry);

                        if (writeTime < cutoff)
                        {
                            if (Directory.Exists(entry)) Directory.Delete(entry, true);
                            else File.Delete(entry);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        public void UpdateArrowVisual(bool isExpanded)
        {
            if (foldArrowText == null || _node == null || !_node.IsDirectory) return;

            if (HasTriangleGlyph())
            {
                foldArrowText.text = "▼";
                foldArrowText.rectTransform.localEulerAngles =
                    new Vector3(0f, 0f, isExpanded ? 0f : 90f);
            }
            else
            {
                foldArrowText.text = isExpanded ? "v" : ">";
                foldArrowText.rectTransform.localEulerAngles = Vector3.zero;
            }
        }

        private void SafeFireAndForget(Func<Task> operation) => _ = FireAndForget(operation);

        private async Task FireAndForget(Func<Task> operation)
        {
            try { await operation().ConfigureAwait(true); }
            catch (Exception ex) { LogErrorSafe($"[RepoBrowserItem] {ex.Message}"); }
        }

        private static void SetButtonActive(Button btn, bool active)
        {
            if (btn != null) btn.gameObject.SetActive(active);
        }

        private static void ActivateButton(Button btn, UnityAction action, string tooltip)
        {
            if (btn == null || action == null) return;
            btn.gameObject.SetActive(true);
            btn.onClick.RemoveListener(action);
            btn.onClick.AddListener(action);
            BindHoverStatic(btn, tooltip);
        }

        private static void BindHoverStatic(Button btn, string tooltipText)
        {
            if (btn == null) return;

            var handler = btn.GetComponent<SVNHoverHandler>();
            if (handler != null)
            {
                handler.SetTooltip(tooltipText);
            }
            else
            {
                Debug.LogWarning($"[RepoBrowser] SVNHoverHandler component is missing on button: {btn.name}", btn);
            }
        }

        private static string SanitizeRichText(string input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            return input.Replace("<", string.Empty).Replace(">", string.Empty);
        }

        private static void LogLineSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogLine(message); } catch { }
        }

        private static void LogErrorSafe(string message)
        {
            if (SVNLogBridge.IsShuttingDown) return;
            try { SVNLogBridge.LogError(message); } catch { }
        }
    }
}
