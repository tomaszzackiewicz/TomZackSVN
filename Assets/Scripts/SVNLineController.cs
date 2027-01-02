using SVN.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.UI;

public class SvnLineController : MonoBehaviour, IPointerClickHandler
{
    public event Action OnHoverEnter;
    public event Action OnHoverExit;
    public event Action<SvnLineController, Vector2> OnSnapshotMenuRequested;

    [SerializeField] private bool isCommitDelegate;
    [SerializeField] private TextMeshProUGUI indentText;
    [SerializeField] private TextMeshProUGUI statusText;
    [SerializeField] private TextMeshProUGUI nameText;
    [SerializeField] private TextMeshProUGUI sizeText;
    [SerializeField] private Button foldButton;
    [SerializeField] private Toggle selectionToggle;
    [SerializeField] private Button fullRowButton;
    [SerializeField] private Button revertBtn;
    [SerializeField] private Button explorerBtn;
    [SerializeField] private Button addBtn;
    [SerializeField] private Button lockBtn;
    [SerializeField] private TextMeshProUGUI lockBtnText;
    [SerializeField] private Button resolveBtn;
    [SerializeField] private Button commitBtn;

    private SvnTreeElement _element;
    private SVNStatus _svnStatus;
    private Image _rowBackground;
    private float _lastClickTime = -10f;
    private string _lastClickPath;
    private const float DoubleClickThreshold = 0.3f;
    private CancellationTokenSource _destroyCts;
    private int _commitBusy;
    private int _lockBusy;
    private bool _isApplyingToggle;
    private TextMeshProUGUI _foldButtonText;
    private CanvasGroup _foldCanvasGroup;

    private CanvasGroup _canvasGroup;

    private UnityAction _onFoldClickDelegate;
    private UnityAction<bool> _onToggleChangedDelegate;
    private UnityAction _onFullRowClickDelegate;
    private UnityAction _onCommitClickDelegate;
    private UnityAction _onLockClickDelegate;
    private Dictionary<Button, SVNHoverHandler> _hoverHandlersCache;
    private LayoutElement _layoutElement;
    private static readonly Dictionary<int, string> IndentCache = new();

    // FIX: pelna rozgrzewka na atrapach tylko raz na proces.
    // Kolejne wiersze puli robily ja niepotrzebnie i warm
    // dochodzilo do 4,9 ms na wiersz.
    private static bool _fullWarmUpDone;

    public SvnTreeElement Element => _element;
    public bool IsCommitDelegate => isCommitDelegate;

    public void RequestSnapshotMenu(Vector2 screenPos)
    {
        if (_element == null || _element.IsFolder) return;

        // FIX: subskrybenci eventu maja pierwszenstwo. Bezposrednie
        // otwarcie panelu zostaje tylko jako fallback, gdy nikt
        // nie podpial sie pod event.
        if (OnSnapshotMenuRequested != null)
        {
            OnSnapshotMenuRequested.Invoke(this, screenPos);
            return;
        }

        FileSnapshotPanel.GetOrFind()?.OpenForElement(_element, screenPos);
    }

    public void OnPointerClick(PointerEventData eventData)
    {
        if (eventData == null || eventData.button != PointerEventData.InputButton.Right)
            return;

        if (_element == null || _element.IsFolder)
            return;

        eventData.Use();
        RequestSnapshotMenu(eventData.position);
    }

    private void Awake()
    {
        _destroyCts = new CancellationTokenSource();
        _onFoldClickDelegate = OnFoldClick;
        _onToggleChangedDelegate = OnToggleChanged;
        _onFullRowClickDelegate = OnFullRowClick;
        _onCommitClickDelegate = () => SafeFireAndForget(OnCommitClickAsync);
        _onLockClickDelegate = () => SafeFireAndForget(OnLockClickAsync);

        if (!TryGetComponent(out _rowBackground))
            _rowBackground = gameObject.AddComponent<Image>();

        if (!TryGetComponent(out _layoutElement))
            _layoutElement = gameObject.AddComponent<LayoutElement>();

        _canvasGroup = GetComponent<CanvasGroup>();

        // FIX: nazwa pliku i rozmiar to czysty tekst. Bez tego nazwa
        // z "<color=...>" byla interpretowana jako rich text TMP.
        if (nameText != null) nameText.richText = false;
        if (sizeText != null) sizeText.richText = false;

        if (foldButton != null)
        {
            _foldButtonText = foldButton.GetComponentInChildren<TextMeshProUGUI>(true);

            // FIX: CanvasGroup folda raz, tutaj, a nie TryGetComponent
            // przy kazdym Setup. Pierwsze dodanie placi prewarm puli.
            if (!foldButton.TryGetComponent(out _foldCanvasGroup))
                _foldCanvasGroup = foldButton.gameObject.AddComponent<CanvasGroup>();
        }

        AttachRightClickForwarder(gameObject);
        if (fullRowButton != null)
            AttachRightClickForwarder(fullRowButton.gameObject);

        // FIX: nie dodajemy SVNHoverHandler do wszystkich przyciskow
        // w Awake. To bylo do 8 AddComponent na kazdy nowy wiersz.
        // Cache'ujemy tylko handlery juz obecne w prefabie, reszte
        // doda leniwie BindHover przy pierwszym tooltipie.
        _hoverHandlersCache = new Dictionary<Button, SVNHoverHandler>();
        Button[] allButtons = GetComponentsInChildren<Button>(true);
        foreach (var btn in allButtons)
        {
            var handler = btn.GetComponent<SVNHoverHandler>();
            if (handler != null)
                _hoverHandlersCache[btn] = handler;
        }
    }

    private void AttachRightClickForwarder(GameObject target)
    {
        if (target == null) return;
        if (!target.TryGetComponent(out SvnRightClickForwarder forwarder))
            forwarder = target.AddComponent<SvnRightClickForwarder>();
        forwarder.Init(this);
    }

    private void OnDisable()
    {
        // FIX: NIE czyscimy tu OnSnapshotMenuRequested.
        // Wiersze sa poolowane: OnDisable leci przy kazdym ukryciu
        // wiersza, a subskrybent podpina sie raz. Czyszczenie tutaj
        // zabijalo menu snapshotow po pierwszym odswiezeniu listy.
        // Eventy czyscimy dopiero w OnDestroy.
    }

    private void OnDestroy()
    {
        _destroyCts?.Cancel();
        var cts = _destroyCts;
        _destroyCts = null;
        if (cts != null)
            _ = Task.Delay(1000).ContinueWith(_ => { try { cts.Dispose(); } catch { } });

        Interlocked.Exchange(ref _commitBusy, 0);
        Interlocked.Exchange(ref _lockBusy, 0);
        RemoveAllButtonListeners();
        _hoverHandlersCache?.Clear();

        OnSnapshotMenuRequested = null;
        OnHoverEnter = null;
        OnHoverExit = null;
    }

    private void SafeFireAndForget(Func<Task> operation)
    {
        if (operation == null) return;
        _ = FireAndForget(operation);
    }

    private async Task FireAndForget(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception ex) { SVNLogBridge.LogError($"[SvnLine] {ex.Message}"); }
    }

    public void Setup(SvnTreeElement element, SVNStatus manager)
    {
        _element = element;
        _svnStatus = manager;
        isCommitDelegate = element != null && element.IsCommitDelegate;

        // FIX: double click nie moze przejsc na inny element po poolingu.
        _lastClickTime = -10f;
        _lastClickPath = null;

        ResetAllButtons();
        ResetFilterVisibility();

        if (_element == null)
        {
            ClearRowTexts();
            if (selectionToggle != null)
            {
                selectionToggle.SetIsOnWithoutNotify(false);
                selectionToggle.interactable = false;
            }
            if (foldButton != null) foldButton.interactable = false;
            if (fullRowButton != null) fullRowButton.interactable = false;
            ApplyRowBackground();
            return;
        }

        RenderIndent();
        RenderStatusAndName();
        SetupFoldButton();
        SetupSelectionToggle();
        SetupFullRowButton();
        SetupActionButtons();
        ApplyRowBackground();
    }

    // FIX: rozgrzewka wiersza w prewarmie puli. Sam Setup(null, null)
    // nie wystarczal: pierwszy prawdziwy Setup folderu kosztowal
    // 6,2 ms, bo RenderStatusAndName, SetupFoldButton,
    // SetupSelectionToggle, SetupFullRowButton, SetupActionButtons
    // i SVNColors wykonywaly sie pierwszy raz dopiero w renderze
    // statusu. Atrapy przechodza te sciezki w wolnej klatce startu,
    // ale tylko na pierwszym wierszu. Kolejne wiersze dostaja
    // wersje lekka: Setup(null, null) i handlery hoverow, bo
    // sciezki kodu sa juz rozgrzane, a pelna wersja kosztowala
    // do 4,9 ms na wiersz. Na koncu Setup(null, null) kasuje
    // listenery z atrap i zostawia wiersz czysty.
    public void WarmUp()
    {
        if (_element != null) return;

        Setup(null, null);

        BindHover(fullRowButton, string.Empty);
        BindHover(explorerBtn, string.Empty);
        BindHover(addBtn, string.Empty);
        BindHover(revertBtn, string.Empty);
        BindHover(resolveBtn, string.Empty);
        BindHover(lockBtn, string.Empty);
        BindHover(commitBtn, string.Empty);

        if (_fullWarmUpDone)
            return;

        _fullWarmUpDone = true;

        // Folder root: RenderStatusAndName folderu, bold, fold,
        // full row roota, explorer.
        Setup(new SvnTreeElement
        {
            FullPath = "__ROOT__",
            Name = "root",
            Depth = 0,
            Status = "M",
            Size = string.Empty,
            IsFolder = true,
            IsExpanded = true,
            IsVisible = true,
            IsChecked = true,
            IsCheckable = true
        }, null);

        // Plik M, chroniony, lock wlasny: indent, [FILE] [M] [P] [K],
        // tooltip z diffem, commit, lock K, revert, explorer.
        // Sciezki add i locka cudzego korzystaja z tych samych
        // metod, wiec osobne atrapy nie sa potrzebne.
        Setup(new SvnTreeElement
        {
            FullPath = "warmup/file.txt",
            Name = "file.txt",
            Depth = 1,
            Status = "M",
            Size = "1 KB",
            Bytes = 1024,
            IsFolder = false,
            IsExpanded = true,
            IsVisible = true,
            IsChecked = true,
            IsCheckable = true,
            IsProtected = true,
            LockedByMe = true,
            DiffStatsLoaded = true,
            AddedLines = 1,
            RemovedLines = 1
        }, null);

        // Wymus generacje meshy TMP teraz, z glifami folda,
        // a nie przy pierwszej przebudowie canvasu po renderze.
        if (statusText != null) statusText.ForceMeshUpdate();
        if (nameText != null) nameText.ForceMeshUpdate();
        if (_foldButtonText != null) _foldButtonText.ForceMeshUpdate();

        Setup(null, null);
        if (_foldButtonText != null)
            _foldButtonText.text = string.Empty;
    }

    private void ResetAllButtons()
    {
        // FIX: przy poolingu kasujemy tez listenery z ActivateButton.
        // Zamykały one stary element, wiec po ponownym pokazaniu
        // przycisku akcja mogla poleciec na poprzednim pliku.
        ResetActionButton(addBtn);
        ResetActionButton(revertBtn);
        ResetActionButton(explorerBtn);
        ResetActionButton(resolveBtn);

        // FIX: listenery wiersza tez kasujemy przed Setup, zeby przy
        // elemencie null nie zostal stary fold / toggle / full row.
        foldButton?.onClick.RemoveListener(_onFoldClickDelegate);
        fullRowButton?.onClick.RemoveListener(_onFullRowClickDelegate);
        fullRowButton?.onClick.RemoveListener(_onFoldClickDelegate);
        selectionToggle?.onValueChanged.RemoveListener(_onToggleChangedDelegate);

        if (lockBtn != null)
        {
            lockBtn.gameObject.SetActive(false);
            lockBtn.interactable = true;
            lockBtn.onClick.RemoveListener(_onLockClickDelegate);
        }

        if (commitBtn != null)
        {
            commitBtn.gameObject.SetActive(false);
            commitBtn.interactable = true;
            commitBtn.onClick.RemoveListener(_onCommitClickDelegate);
        }
    }

    private static void ResetActionButton(Button btn)
    {
        if (btn == null) return;
        btn.gameObject.SetActive(false);
        btn.interactable = true;
        btn.onClick.RemoveAllListeners();
    }

    private void ResetFilterVisibility()
    {
        // FIX: wiersz po filtrze mogl zostac z alpha 0 / ignoreLayout
        // i po poolingu nowy element byl niewidoczny.
        if (_layoutElement != null)
            _layoutElement.ignoreLayout = false;

        if (_canvasGroup != null)
        {
            _canvasGroup.alpha = 1f;
            _canvasGroup.blocksRaycasts = true;
        }
    }

    private void ClearRowTexts()
    {
        if (indentText != null) indentText.text = string.Empty;
        if (statusText != null) statusText.text = string.Empty;
        if (nameText != null)
        {
            nameText.text = string.Empty;
            nameText.alpha = 1f;
        }
        if (sizeText != null) sizeText.text = string.Empty;
    }

    private void RenderIndent()
    {
        if (indentText == null) return;

        int depth = _element.Depth;
        float targetWidth = depth <= 0 ? 0f : depth * 30f;
        indentText.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, targetWidth);

        if (depth <= 0)
        {
            indentText.text = string.Empty;
            return;
        }

        if (!IndentCache.TryGetValue(depth, out string cached))
        {
            var sb = new StringBuilder(depth * 4);
            for (int i = 0; i < depth; i++)
                sb.Append(i == depth - 1 ? "└─ " : " |  ");
            cached = sb.ToString();
            IndentCache[depth] = cached;
        }

        indentText.text = cached;
    }

    private void RenderStatusAndName()
    {
        bool isRoot = IsRootElement(_element.FullPath);

        string statusHex = SVNColors.GetStatusHex(_element.Status);
        bool hasStatus = !string.IsNullOrEmpty(_element.Status)
                         && _element.Status != " "
                         && _element.Status != "DIR";

        string statusMark = hasStatus
            ? $" <color={statusHex}><b>[{_element.Status}]</b></color>"
            : "";

        string protTag =
            _element.IsProtectionRemovalPending ? $" <color={SVNColors.Warning}><b>[P-]</b></color>" :
            _element.IsProtected ? $" <color={SVNColors.Warning}><b>[P]</b></color>" : "";

        // FIX: status locka widoczny także dla plików D/!, przy których
        // przycisk locka był wcześniej ukrywany.
        string lockTag =
            _element.LockedByMe ? $" <color={SVNColors.StatusLockedByMe}><b>[K]</b></color>" :
            _element.LockedByOther ? $" <color={SVNColors.StatusLockedByOther}><b>[O]</b></color>" : "";

        if (nameText != null)
        {
            nameText.fontStyle = FontStyles.Normal;
            nameText.color = Color.white;
        }

        if (_element.IsFolder)
        {
            string typeMark = isRoot
                ? $"<color={SVNColors.DirHex}><b>[ROOT]</b></color>"
                : $"<color={SVNColors.DirHex}><b>[DIR]</b></color>";

            if (statusText != null)
            {
                statusText.text = $"{typeMark}{statusMark}{protTag}{lockTag}";
                statusText.color = Color.white;
            }

            if (nameText != null)
            {
                nameText.text = _element.Name ?? string.Empty;
                nameText.color = SVNColors.DirNameColor;
                nameText.fontStyle = FontStyles.Bold;
            }

            if (sizeText != null)
                sizeText.text = "";
        }
        else
        {
            if (statusText != null)
            {
                string typeMark = $"<color={SVNColors.FileHex}>[FILE]</color>";
                statusText.text = $"{typeMark}{statusMark}{protTag}{lockTag}";
                statusText.color = Color.white;
            }

            if (nameText != null)
            {
                nameText.text = _element.Name ?? string.Empty;
                nameText.color = SVNColors.FileNameColor;
            }

            if (sizeText != null)
                sizeText.text = _element.IsCommitDelegate ? "" : (_element.Size ?? "");
        }
    }

    private void SetupFoldButton()
    {
        if (foldButton == null || _onFoldClickDelegate == null) return;

        // FIX: CanvasGroup z cache z Awake, bez TryGetComponent
        // przy kazdym Setup.
        if (_foldCanvasGroup == null &&
            !foldButton.TryGetComponent(out _foldCanvasGroup))
            _foldCanvasGroup = foldButton.gameObject.AddComponent<CanvasGroup>();

        var cg = _foldCanvasGroup;

        if (_element.IsFolder)
        {
            foldButton.interactable = true;
            cg.alpha = 1f;
            cg.interactable = true;
            cg.blocksRaycasts = true;

            if (_foldButtonText == null)
                _foldButtonText = foldButton.GetComponentInChildren<TextMeshProUGUI>(true);

            if (_foldButtonText != null)
            {
                _foldButtonText.text = "▼";
                _foldButtonText.rectTransform.localRotation = Quaternion.Euler(0, 0, _element.IsExpanded ? 0f : 90f);
            }

            foldButton.onClick.RemoveListener(_onFoldClickDelegate);
            foldButton.onClick.AddListener(_onFoldClickDelegate);
        }
        else
        {
            foldButton.interactable = false;
            cg.alpha = 0f;
            cg.interactable = false;
            cg.blocksRaycasts = false;
            foldButton.onClick.RemoveListener(_onFoldClickDelegate);
        }
    }

    private void SetupSelectionToggle()
    {
        if (selectionToggle == null || _onToggleChangedDelegate == null) return;

        selectionToggle.onValueChanged.RemoveListener(_onToggleChangedDelegate);

        // FIX: samo "?" nie wystarcza. Plik ? lockowany przez innego
        // ma IsCheckable=false i toggle ma byc nieaktywny.
        bool canCheck = _element.IsCheckable;
        selectionToggle.interactable = canCheck;

        if (!canCheck && _element.IsChecked)
            _element.IsChecked = false;

        selectionToggle.SetIsOnWithoutNotify(_element.IsChecked);

        if (nameText != null)
            nameText.alpha = _element.IsChecked ? 1f : 0.6f;

        selectionToggle.onValueChanged.AddListener(_onToggleChangedDelegate);
    }

    private void OnToggleChanged(bool val)
    {
        if (_isApplyingToggle) return;
        if (_element == null) return;

        _isApplyingToggle = true;
        try
        {
            bool actual = val && _element.IsCheckable;
            _element.IsChecked = actual;

            if (nameText != null)
                nameText.alpha = actual ? 1f : 0.6f;

            if (_svnStatus == null) return;

            var all = _svnStatus.GetCurrentData();
            if (all == null || all.Count == 0)
            {
                if (_element.IsFolder)
                    _svnStatus.ToggleChildrenSelection(_element, val);
                _svnStatus.UpdateParentSelection(_element.FullPath);
                _svnStatus.NotifySelectionChanged();
                return;
            }

            string myPath = NormalizePath(_element.FullPath);
            var counterpart = all.FirstOrDefault(e => e != null &&
                string.Equals(NormalizePath(e.FullPath), myPath, StringComparison.OrdinalIgnoreCase));
            if (counterpart != null && !ReferenceEquals(counterpart, _element))
                counterpart.IsChecked = val && counterpart.IsCheckable;

            if (_element.IsFolder)
                SetDescendantsChecked(all, myPath, val);

            UpdateParentsCorrect(all, myPath);

            _svnStatus.NotifySelectionChanged();
        }
        finally
        {
            _isApplyingToggle = false;
        }
    }

    private static void SetDescendantsChecked(List<SvnTreeElement> all, string folderPath, bool val)
    {
        if (all == null || string.IsNullOrEmpty(folderPath)) return;
        string prefix = folderPath + "/";
        foreach (var e in all)
        {
            if (e == null) continue;
            string p = NormalizePath(e.FullPath);
            if (!p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;

            // FIX: zaznaczenie folderu nie moze zaznaczyc konfliktow,
            // obstructed, lockow innych ani folderu C/~. Folder DIR
            // ma IsCheckable=true, wiec wyglad drzewa dziala dalej.
            e.IsChecked = val && e.IsCheckable;
        }
    }

    private static void UpdateParentsCorrect(List<SvnTreeElement> all, string changedPath)
    {
        if (all == null || string.IsNullOrEmpty(changedPath)) return;

        string currentPath = changedPath;
        int lastSlash;

        while ((lastSlash = currentPath.LastIndexOf('/')) > 0)
        {
            string parentPath = currentPath.Substring(0, lastSlash);
            if (IsRootElement(parentPath)) break;

            SvnTreeElement parent = null;
            foreach (var e in all)
            {
                // FIX: FullPath moze miec backslashe, parentPath jest
                // juz znormalizowane. Bez normalizacji rodzic sie
                // nie znajdowal i checkbox folderu nie aktualizowal sie.
                if (e != null && string.Equals(NormalizePath(e.FullPath), parentPath, StringComparison.OrdinalIgnoreCase))
                {
                    parent = e;
                    break;
                }
            }

            if (parent == null) break;

            // FIX: rodzic z wlasna zmiana zostaje zaznaczony, inaczej
            // odznaczenie jednego dziecka wyrzucalo z commita np.
            // zmiane wlasciwosci folderu M albo sam folder A/?/D.
            bool parentHasOwnChange = parent.Status == "M" || parent.Status == "A" || parent.Status == "?" ||
                                      parent.Status == "D" || parent.Status == "R" || parent.Status == "!";
            if (parentHasOwnChange && parent.IsCheckable)
            {
                parent.IsChecked = true;
                currentPath = parentPath;
                continue;
            }

            string prefix = parentPath + "/";
            int checkedCount = 0;
            int totalCheckableDescendants = 0;

            foreach (var e in all)
            {
                if (e == null || string.IsNullOrEmpty(e.FullPath)) continue;

                string descendantPath = NormalizePath(e.FullPath);
                if (descendantPath.Length > prefix.Length &&
                    descendantPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    // FIX: puste foldery DIR i niezaznaczalne dzieci
                    // nie moga blokowac zaznaczenia rodzica.
                    bool countable = e.IsCheckable &&
                        (!e.IsFolder || e.Status == "M" || e.Status == "A" || e.Status == "?" ||
                         e.Status == "D" || e.Status == "R" || e.Status == "!");
                    if (countable)
                    {
                        totalCheckableDescendants++;
                        if (e.IsChecked)
                            checkedCount++;
                    }
                }
            }

            if (totalCheckableDescendants > 0)
                parent.IsChecked = checkedCount == totalCheckableDescendants;
            else if (!parentHasOwnChange)
                parent.IsChecked = false;

            currentPath = parentPath;
        }
    }

    private static string NormalizePath(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return "";

        // FIX: wiekszosc sciezek z SVNStatus jest juz znormalizowana.
        // Bez tego kazdy toggle alokowal string dla kazdego elementu
        // na kazdym poziomie rodzica.
        if (p.IndexOf('\\') < 0 &&
            p[0] != '/' && p[p.Length - 1] != '/' &&
            !char.IsWhiteSpace(p[0]) && !char.IsWhiteSpace(p[p.Length - 1]))
            return p;

        return p.Replace('\\', '/').Trim().Trim('/');
    }

    private static string GetParentPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        int slash = path.LastIndexOf('/');
        return slash > 0 ? path.Substring(0, slash) : string.Empty;
    }

    private void SetupFullRowButton()
    {
        if (fullRowButton == null || _onFullRowClickDelegate == null) return;

        fullRowButton.onClick.RemoveListener(_onFoldClickDelegate);
        fullRowButton.onClick.RemoveListener(_onFullRowClickDelegate);

        bool isRootMeta = IsRootElement(_element.FullPath);
        bool isFolder = _element.IsFolder;
        bool isFile = !isFolder;
        bool hasStatus = !string.IsNullOrEmpty(_element.Status) && _element.Status != " " && _element.Status != "?" && _element.Status != "DIR";
        bool canDiff = !isRootMeta && isFile && hasStatus;

        if (isRootMeta)
        {
            fullRowButton.interactable = true;
            fullRowButton.onClick.AddListener(_onFullRowClickDelegate);
            BindHover(fullRowButton, "Repository root change (M .)");
            return;
        }

        if (canDiff)
        {
            fullRowButton.interactable = true;
            fullRowButton.onClick.AddListener(_onFullRowClickDelegate);

            var tooltip = new StringBuilder();
            tooltip.Append($"Path: {_element.FullPath} | Status: {_element.Status}");
            if (!string.IsNullOrEmpty(_element.Size)) tooltip.Append($" | Size: {_element.Size}");
            if (_element.LockedByMe) tooltip.Append(" | Locked by you");
            else if (_element.LockedByOther) tooltip.Append(" | Locked by another user");
            if (_element.IsProtected) tooltip.Append(" | Protected (svn:needs-lock)");
            if (_element.DiffStatsLoaded) tooltip.Append($" | Diff: +{_element.AddedLines} -{_element.RemovedLines}");
            tooltip.Append(" | Click: Preview | Double-Click: External Diff | Right-Click: Snapshots");

            BindHover(fullRowButton, tooltip.ToString());
        }
        else if (isFolder)
        {
            fullRowButton.interactable = true;
            fullRowButton.onClick.AddListener(_onFoldClickDelegate);
            BindHover(fullRowButton, _element.IsExpanded ? "Click to collapse" : "Click to expand");
        }
        else
        {
            fullRowButton.interactable = false;
            BindHover(fullRowButton, "No actionable change.");
        }
    }

    private void SetupActionButtons()
    {
        string status = _element.Status ?? string.Empty;
        var element = _element;
        bool isUnversioned = status == "?";
        bool isMissingOrDeleted = status == "!" || status == "D";
        bool hasChanges = !string.IsNullOrEmpty(status) && status != " ";

        if (_element.IsFolder)
        {
            if (explorerBtn != null)
            {
                ActivateButton(explorerBtn, () =>
                {
                    SVNManager.Instance?.GetModule<SVNExternal>()?.OpenInExplorerAndSelect(element.FullPath);
                }, "Open location in Windows Explorer.");
            }

            if (isUnversioned && addBtn != null)
                ActivateButton(addBtn, () => SVNManager.Instance?.GetModule<SVNAdd>()?.AddSingleItem(element), "Add this unversioned folder to SVN control.");

            if (status.IndexOf('C') >= 0 && resolveBtn != null)
                ActivateButton(resolveBtn, () => SVNManager.Instance?.PanelHandler?.Button_OpenResolve(), "This folder has conflicts. Click to open Resolve panel.");

            return;
        }

        if (!hasChanges)
        {
            if (explorerBtn != null)
            {
                ActivateButton(explorerBtn, () =>
                {
                    SVNManager.Instance?.GetModule<SVNExternal>()?.OpenInExplorerAndSelect(element.FullPath);
                }, "Open location in Windows Explorer.");
            }
            return;
        }

        if (isUnversioned && addBtn != null)
            ActivateButton(addBtn, () => SVNManager.Instance?.GetModule<SVNAdd>()?.AddSingleItem(element), "Add this unversioned file to SVN control.");

        if (status.IndexOf('C') >= 0 && resolveBtn != null)
            ActivateButton(resolveBtn, () => SVNManager.Instance?.PanelHandler?.Button_OpenResolve(), "This file has conflicts. Click to open Resolve panel.");

        if (!isUnversioned && status != "!" && status != "C" && commitBtn != null)
        {
            commitBtn.gameObject.SetActive(true);
            commitBtn.onClick.RemoveListener(_onCommitClickDelegate);
            commitBtn.onClick.AddListener(_onCommitClickDelegate);

            // FIX: ten sam guard co w OnCommitClickAsync, tylko
            // pokazany od razu na przycisku. Zablokowany commit jest
            // wyszarzony i tooltip mowi dlaczego, zamiast konczyc
            // sie bledem E160037 z serwera.
            bool canCommit = !TryGetSingleCommitBlockReason(element, out string blockReason);
            commitBtn.interactable = canCommit;
            BindHover(commitBtn, canCommit ? "Commit only this file." : blockReason);
        }

        SetupLockButton(status, isUnversioned, isMissingOrDeleted);

        if (!isUnversioned && revertBtn != null)
            ActivateButton(revertBtn, () => SVNManager.Instance?.GetModule<SVNRevert>()?.RevertSingleItem(element), "Discard local changes and restore to repository version.");

        if (explorerBtn != null)
        {
            ActivateButton(explorerBtn, () =>
            {
                var ext = SVNManager.Instance?.GetModule<SVNExternal>();
                if (isMissingOrDeleted) ext?.OpenInExplorer();
                else ext?.OpenInExplorerAndSelect(element.FullPath);
            }, "Open file location in Windows Explorer.");
        }
    }

    // FIX: nie statyczne. Statyczna wersja omijala cache hoverow
    // i robila GetComponent przy kazdej aktywacji przycisku.
    private void ActivateButton(Button btn, Action action, string tooltip)
    {
        if (btn == null || action == null) return;

        btn.gameObject.SetActive(true);
        btn.onClick.RemoveAllListeners();
        btn.onClick.AddListener(() => action());
        BindHover(btn, tooltip);
    }

    private void SetupLockButton(string status, bool isUnversioned, bool isMissingOrDeleted)
    {
        if (lockBtn == null) return;

        bool hasServerLock = _element.LockedByMe || _element.LockedByOther;

        // FIX: pliku D/! nie da się zalockować, ale jeśli ma lock na
        // serwerze, przycisk musi być widoczny. Własny lock trzeba
        // odblokować przed commitem usunięcia, a cudzy ma być widoczny
        // jako [O].
        bool canLock = !isUnversioned && status != "A"
                       && (!isMissingOrDeleted || hasServerLock);
        if (!canLock)
        {
            lockBtn.gameObject.SetActive(false);
            return;
        }

        lockBtn.gameObject.SetActive(true);
        lockBtn.onClick.RemoveListener(_onLockClickDelegate);
        lockBtn.onClick.AddListener(_onLockClickDelegate);
        lockBtn.interactable = true;

        UpdateLockButtonVisuals();
    }

    private void UpdateLockButtonVisuals()
    {
        if (lockBtnText == null || lockBtn == null || _element == null) return;

        if (_element.LockedByOther)
        {
            lockBtnText.text = $"<color={SVNColors.StatusLockedByOther}>O</color>";
            lockBtn.interactable = false;
            BindHover(lockBtn, "Locked by another user. Use the dedicated Lock Panel to force steal.");
        }
        else if (_element.LockedByMe)
        {
            lockBtnText.text = $"<color={SVNColors.StatusLockedByMe}>K</color>";
            lockBtn.interactable = true;
            BindHover(lockBtn, _element.Status == "D" || _element.Status == "!"
                ? "Click to unlock. Deleted file must be unlocked before committing the deletion."
                : "Click to unlock.");
        }
        else
        {
            lockBtnText.text = $"<color={SVNColors.Info}>U</color>";
            lockBtn.interactable = true;

            BindHover(lockBtn, _element.IsProtected
                ? "Click to lock. File is protected (svn:needs-lock), read-only until you hold the lock."
                : "Click to lock.");
        }
    }

    // FIX: guard commita pojedynczego pliku. Wczesniej commit z wiersza
    // szedl prosto do svn commit, bez sprawdzen z SVNCommitGuard:
    // cudzy lock, wlasny lock na pliku D, konflikt i needs-lock bez
    // locka konczyly sie bledem serwera (m.in. E160037).
    private bool TryGetSingleCommitBlockReason(SvnTreeElement element, out string reason, bool checkAncestors = false)
    {
        reason = null;

        if (element == null || element.IsFolder)
        {
            reason = "Nothing to commit.";
            return true;
        }

        string status = (element.Status ?? string.Empty).Trim();

        if (status.Length == 0 || status == "DIR")
        {
            reason = "No local changes to commit.";
            return true;
        }

        if (status.IndexOf('?') >= 0)
        {
            reason = "Unversioned file. Add it to SVN first.";
            return true;
        }

        if (status.IndexOf('!') >= 0)
        {
            reason = "Missing file. Restore it or schedule deletion first.";
            return true;
        }

        if (status.IndexOf('C') >= 0)
        {
            reason = "Conflicted file. Resolve conflicts first.";
            return true;
        }

        if (status.IndexOf('~') >= 0)
        {
            reason = "Obstructed file. Fix it first.";
            return true;
        }

        if (status.IndexOf('I') >= 0)
        {
            reason = "Ignored file cannot be committed.";
            return true;
        }

        if (element.LockedByOther)
        {
            reason = "Locked by another user. Use the Lock Panel to steal or wait for unlock.";
            return true;
        }

        if (element.LockedByMe && status.IndexOf('D') >= 0)
        {
            reason = "Unlock this deleted file first (K button), then commit the deletion.";
            return true;
        }

        bool needsLockForCommit =
            element.IsProtected
            && !element.LockedByMe
            && (status.IndexOf('M') >= 0 || status.IndexOf('R') >= 0);

        if (needsLockForCommit)
        {
            reason = "Protected file (svn:needs-lock). Lock it first (U button), then commit.";
            return true;
        }

        // FIX: plik A pod folderem ?/A i plik D pod folderem D nie
        // commitują się osobno. Sprawdzane tylko przy kliknięciu,
        // nie przy renderze każdego wiersza.
        if (checkAncestors &&
            (status.IndexOf('A') >= 0 || status.IndexOf('D') >= 0) &&
            _svnStatus != null)
        {
            var all = _svnStatus.GetCurrentData();
            if (all != null)
            {
                string parentPath = GetParentPath(NormalizePath(element.FullPath));
                while (!string.IsNullOrEmpty(parentPath))
                {
                    var parent = all.FirstOrDefault(e => e != null &&
                        string.Equals(NormalizePath(e.FullPath), parentPath, StringComparison.OrdinalIgnoreCase));

                    if (parent != null &&
                        (parent.Status == "?" || parent.Status == "A" || parent.Status == "D"))
                    {
                        reason = "Parent folder is not committed yet. Use Commit Selected for the whole folder.";
                        return true;
                    }

                    parentPath = GetParentPath(parentPath);
                }
            }
        }

        return false;
    }

    private async Task OnCommitClickAsync()
    {
        var cts = _destroyCts;
        if (cts == null || cts.IsCancellationRequested) return;
        var token = cts.Token;

        // FIX: lapie element raz. Wiersz jest poolowany, wiec _element
        // moze sie zmienic w trakcie await i commit/log poszedlby
        // na innym pliku niz klikniety.
        var element = _element;

        if (TryGetSingleCommitBlockReason(element, out string blockReason, checkAncestors: true))
        {
            SVNLogBridge.LogLine($"<color={SVNColors.Warning}>Commit blocked:</color> {blockReason}");
            return;
        }

        if (Interlocked.Exchange(ref _commitBusy, 1) == 1) return;

        string msgFile = null;
        try
        {
            var manager = SVNManager.Instance;
            if (manager == null) return;

            string safeName = (element.Name ?? "file").Replace("\"", "'");
            var sb = new StringBuilder(safeName.Length);
            foreach (char c in $"Commit {safeName}")
                if (!char.IsControl(c)) sb.Append(c);
            string message = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(message)) message = "Commit single file";

            msgFile = Path.Combine(Path.GetTempPath(), $"svn_line_msg_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(msgFile, message, new UTF8Encoding(false), token);

            string result = await SvnRunner.RunAsync(
                BuildSingleCommitCommand(element, msgFile),
                manager.WorkingDir,
                false,
                token);

            if (this == null) return;

            if (result != null && result.Contains("Committed revision"))
            {
                SVNLogBridge.LogLine($"<color={SVNColors.Success}>Committed:</color> {element.Name}");

                SVNStatus.ClearLockCache();
                manager.DiskChangesDetected = true;

                await manager.RefreshStatus(force: true);
            }
            else
            {
                SVNLogBridge.LogLine($"<color={SVNColors.Warning}>Commit result:</color> {result}");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (this != null)
                SVNLogBridge.LogError($"Commit failed: {ex.Message}");
        }
        finally
        {
            if (msgFile != null) { try { if (File.Exists(msgFile)) File.Delete(msgFile); } catch { } }
            Interlocked.Exchange(ref _commitBusy, 0);
        }
    }

    private static string BuildSingleCommitCommand(SvnTreeElement element, string msgFilePath)
    {
        string escapedPath = (element?.FullPath ?? string.Empty).Replace("\"", "\\\"");
        // FIX: "--" chroni sciezke zaczynajaca sie od "-" przed
        // potraktowaniem jej jako opcji svn.
        return $"commit -F \"{msgFilePath}\" -- \"{escapedPath}\"";
    }

    private async Task OnLockClickAsync()
    {
        var cts = _destroyCts;
        if (cts == null || cts.IsCancellationRequested) return;

        var element = _element;
        var lockModule = SVNManager.Instance?.GetModule<SVNLock>();
        if (lockModule == null || element == null) return;

        // FIX: podwojny klik nie moze zrobic lock+unlock.
        if (Interlocked.Exchange(ref _lockBusy, 1) == 1) return;

        if (lockBtnText != null)
            lockBtnText.text = "…";
        if (lockBtn != null)
            lockBtn.interactable = false;

        try
        {
            await lockModule.ToggleLockSingleItem(element);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.Exchange(ref _lockBusy, 0);

            // FIX: jak wiersz zostal w miedzyczasie przepiety na inny
            // element (pooling), nie ruszamy jego przycisku.
            if (this != null && ReferenceEquals(_element, element))
            {
                if (lockBtn != null)
                    lockBtn.interactable = true;
                UpdateLockButtonVisuals();
            }
        }
    }

    private void OnFullRowClick()
    {
        if (_element == null || string.IsNullOrEmpty(_element.FullPath)) return;

        string path = _element.FullPath;
        float elapsed = Time.time - _lastClickTime;
        var diffModule = SVNManager.Instance?.GetModule<SVNDiff>();
        if (diffModule == null) return;

        // FIX: double click tylko na tej samej sciezce i tylko raz.
        // Wczesniej trzeci klik tez lapal sie jako double, a po
        // poolingu klik innego pliku mogl otworzyc external diff.
        if (elapsed <= DoubleClickThreshold &&
            string.Equals(_lastClickPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _lastClickTime = -10f;
            _lastClickPath = null;
            SafeFireAndForget(() => diffModule.ShowDiff(path));
        }
        else
        {
            _lastClickTime = Time.time;
            _lastClickPath = path;
            SafeFireAndForget(() => diffModule.ShowPreviewInUnity(path));
        }
    }

    private void OnFoldClick()
    {
        if (_svnStatus == null || _element == null) return;
        _svnStatus.ToggleFolderVisibility(_element);
    }

    private void BindHover(Button btn, string tooltipText)
    {
        if (btn == null) return;

        if (_hoverHandlersCache != null
            && _hoverHandlersCache.TryGetValue(btn, out var handler)
            && handler != null)
        {
            handler.TooltipText = tooltipText;
            return;
        }

        handler = btn.GetComponent<SVNHoverHandler>();
        if (handler == null)
            handler = btn.gameObject.AddComponent<SVNHoverHandler>();

        // FIX: wynik trafia do cache. Wczesniej przy braku wpisu
        // kazdy Setup robil GetComponent od nowa.
        if (_hoverHandlersCache != null)
            _hoverHandlersCache[btn] = handler;

        handler.TooltipText = tooltipText;
    }

    private void ApplyRowBackground()
    {
        if (_rowBackground == null) return;
        _rowBackground.color = _element == null
            ? Color.white
            : SVNColors.GetRowBackgroundColor(_element.Status);
    }

    public void ApplyFilter(string filterText)
    {
        if (_layoutElement == null || _element == null) return;

        if (string.IsNullOrWhiteSpace(filterText))
        {
            if (!gameObject.activeSelf) gameObject.SetActive(true);
            _layoutElement.ignoreLayout = false;

            if (_canvasGroup != null) { _canvasGroup.alpha = 1f; _canvasGroup.blocksRaycasts = true; }
            return;
        }

        string f = filterText.Trim();

        // FIX: Name / FullPath / Status moga byc null (np. wiersz
        // jeszcze bez statusu). Wczesniej filtr wywalal sie na
        // NullReferenceException i cala lista przestawala sie filtrowac.
        bool matches =
            (_element.Name ?? string.Empty).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 ||
            (_element.FullPath ?? string.Empty).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0 ||
            (_element.Status ?? string.Empty).IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;

        if (matches)
        {
            // FIX: wiersz ukryty wczesniej przez SetActive(false)
            // (brak CanvasGroup) musi wrocic, inaczej pasujacy
            // element zostawal niewidoczny.
            if (!gameObject.activeSelf) gameObject.SetActive(true);
            _layoutElement.ignoreLayout = false;
            if (_canvasGroup != null) { _canvasGroup.alpha = 1f; _canvasGroup.blocksRaycasts = true; }
        }
        else
        {
            _layoutElement.ignoreLayout = true;

            if (_canvasGroup != null)
            {
                _canvasGroup.alpha = 0f;
                _canvasGroup.blocksRaycasts = false;
            }
            else
            {
                gameObject.SetActive(false);
            }
        }
    }

    private static bool IsRootElement(string fullPath) =>
        fullPath == ".svn-root" || fullPath == "__ROOT__";

    private static void SetButtonActive(Button btn, bool active)
    {
        if (btn != null)
            btn.gameObject.SetActive(active);
    }

    private void RemoveAllButtonListeners()
    {
        foldButton?.onClick.RemoveListener(_onFoldClickDelegate);
        selectionToggle?.onValueChanged.RemoveListener(_onToggleChangedDelegate);
        fullRowButton?.onClick.RemoveListener(_onFullRowClickDelegate);
        fullRowButton?.onClick.RemoveListener(_onFoldClickDelegate);
        commitBtn?.onClick.RemoveListener(_onCommitClickDelegate);
        lockBtn?.onClick.RemoveListener(_onLockClickDelegate);
        addBtn?.onClick.RemoveAllListeners();
        revertBtn?.onClick.RemoveAllListeners();
        explorerBtn?.onClick.RemoveAllListeners();
        resolveBtn?.onClick.RemoveAllListeners();
    }
}